using RenzoBackend.Data;
using RenzoBackend.Hubs;
using RenzoBackend.Models;
using RenzoBackend.Services;
using RenzoBackend.Services.Auth;
using RenzoBackend.Services.Background;
using RenzoBackend.Services.Settings;
using RenzoBackend.Utils;
using Microsoft.AspNetCore.Cors.Infrastructure;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Mihon.ExtensionsBridge.Core.Extensions;
using Mihon.ExtensionsBridge.Models.Configuration;
using Serilog;
using Serilog.Extensions.Logging;
using System.Threading.RateLimiting;
using ILogger = Microsoft.Extensions.Logging.ILogger;

namespace RenzoBackend
{
    public class Startup
    {
        public IConfiguration Configuration { get; }
        private ILogger? _logger;

        public ILogger Logger
        {
            get
            {
                if (_logger == null)
                    _logger = LoggerInfrastructure.CreateAppLogger<Startup>(EnvironmentSetup.AppRenzo);
                return _logger;
            }
        }

        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public void ConfigureServices(IServiceCollection services)
        {
            Serilog.ILogger logger = Log.Logger;
            services.AddSerilog(logger, false, null);
            services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(sp =>
            {
                return new LibraryTaggingLoggerFactory(new SerilogLoggerFactory(Log.Logger, false));
            }));

            Logger.LogInformation("Initializing Renzo Shiori...");

            services.AddOpenApi();
            services.AddControllers().AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNamingPolicy = null;
            })
            // [ApiController] rejects a request whose body fails model binding BEFORE
            // the action runs, and the built-in 400 is written without a single log
            // line. That makes a malformed payload indistinguishable from "the button
            // did nothing" — the client sees a bare 400, the server records nothing,
            // and there is no way to tell the two apart after the fact. Log which
            // field failed and why, then return the standard response unchanged.
            .ConfigureApiBehaviorOptions(options =>
            {
                options.InvalidModelStateResponseFactory = context =>
                {
                    ILogger logger = context.HttpContext.RequestServices
                        .GetRequiredService<ILoggerFactory>()
                        .CreateLogger("ModelBinding");

                    string errors = string.Join("; ", context.ModelState
                        .Where(kv => kv.Value?.Errors.Count > 0)
                        .Select(kv => $"{(string.IsNullOrEmpty(kv.Key) ? "(body)" : kv.Key)}: " +
                            string.Join(" | ", kv.Value!.Errors.Select(e =>
                                string.IsNullOrEmpty(e.ErrorMessage)
                                    ? e.Exception?.Message ?? "invalid"
                                    : e.ErrorMessage))));

                    logger.LogWarning("Rejected {Method} {Path} — request body failed validation: {Errors}",
                        context.HttpContext.Request.Method,
                        context.HttpContext.Request.Path,
                        errors);

                    return new BadRequestObjectResult(new ValidationProblemDetails(context.ModelState));
                };
            });
            services.AddEndpointsApiExplorer();
            services.AddSwaggerGen();
            services.Configure<HostOptions>(opts => opts.ShutdownTimeout = TimeSpan.FromSeconds(10));

            // CORS policy is resolved per request by DynamicCorsPolicyProvider from the
            // WebUI-editable AllowedOrigins setting (Settings → Security), so origin
            // changes apply live. Seed the runtime snapshot from the legacy top-level
            // appsettings.json keys so pre-UI configs keep working until first save;
            // SettingsService overwrites the snapshot with DB-persisted values on load.
            RuntimeSecuritySettings.Set(
                Configuration.GetSection("AllowedOrigins").Get<string[]>(),
                Configuration.GetValue<int>("Authentication:SessionExpirationHours", 24),
                Configuration.GetValue<int>("Authentication:RememberMeExpirationDays", 90));
            services.AddCors();
            services.AddSingleton<ICorsPolicyProvider, DynamicCorsPolicyProvider>();

            // Rate limiting: IP-scoped fixed window specifically for the login endpoint,
            // as a brute-force mitigation. RemoteIpAddress reflects the real client IP
            // (not Cloudflare's edge IP) because UseForwardedHeaders() runs before this
            // is ever evaluated per-request, reading X-Forwarded-For from the tunnel.
            services.AddRateLimiter(options =>
            {
                options.AddPolicy("login", context =>
                    RateLimitPartition.GetFixedWindowLimiter(
                        partitionKey: context.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                        factory: _ => new FixedWindowRateLimiterOptions
                        {
                            Window = TimeSpan.FromMinutes(1),
                            PermitLimit = 5,
                            QueueLimit = 0
                        }));

                options.OnRejected = async (context, token) =>
                {
                    context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                    context.HttpContext.Response.ContentType = "application/json";
                    await context.HttpContext.Response.WriteAsync(
                        "{\"error\":\"Too many login attempts. Please wait a minute and try again.\"}", token);
                };
            });

            services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;
                options.Providers.Add<BrotliCompressionProvider>();
                services.AddScoped<GzipCompressionProvider>();
                options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(["application/json"]);
            });
            services.AddSignalR();
            services.AddHttpContextAccessor();
            services.AddMemoryCache();
            services.AddDataProtection();
            services.Configure<Paths>(a =>
            {
                a.BridgeFolder = Configuration.GetValue<string>("BridgeFolder", "extensions");
                a.TempFolder = Configuration.GetValue<string>("TempFolder", string.Empty);
            });
            services.Configure<CacheOptions>(options =>
            {
                options.CachePath = Configuration.GetValue<string>("ThumbCacheFolder", "thumbs");
                options.AgeInDays = Configuration.GetValue<int>("CacheCheckInDays", 7);
            });

            services.AddExtensionsBridge();

            // Add consolidated services
            services.AddImportService();
            services.AddSeriesServices();
            services.AddJobServices();
            services.AddProviderServices();
            services.AddSearchServices();
            services.AddDownloadServices();
            services.AddHelperServices();
            services.AddRenzoJsonService();   // Singleton: shared per-file lock for renzo.json atomicity
            services.AddBackgroundServices();
            services.AddAuthServices();
            services.AddReadStateServices();
            services.AddOpdsServices();
            services.AddScrobblingServices(Configuration);
            services.AddMcpServices();

            // Configure ForwardedHeaders to support reverse proxy SSL termination.
            // Without this, Kestrel is unaware of the original HTTPS scheme when deployed
            // behind a reverse proxy (Nginx, Traefik, Caddy, etc.), causing redirects to
            // incorrectly use http:// instead of https://.
            services.Configure<ForwardedHeadersOptions>(options => ConfigureForwardedHeaders(options, Configuration));

            // Register AppDbContext with SQLite provider, using the connection string from configuration (now points to runtime/renzo.db)
            services.AddDbContext<AppDbContext>(options => options.UseSqlite(Configuration.GetConnectionString("DefaultConnection")));
            services.AddHostedService<StartupHostedService>();
            // Keeps coin/paid-site logins from silently lapsing — an expired session
            // reads as "no new chapters", not as an error.
            services.AddHostedService<Services.Background.SiteSessionRefreshService>();
            // Follows a source to its new domain: stored links, covers and the
            // site login move with it.
            services.AddHostedService<Services.Background.SourceMoveService>();
        }

        /// <summary>Which peers may set the client IP and scheme via X-Forwarded-*.</summary>
        internal static void ConfigureForwardedHeaders(ForwardedHeadersOptions options, IConfiguration configuration)
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            // Trust X-Forwarded-* from loopback ONLY. The container runs with
            // host networking and the LAN reaches Kestrel directly, so trusting
            // every peer (as this once did) let any LAN client pick its own IP
            // per request: a fresh login rate-limit bucket every time, and a
            // made-up address on the TV-pairing approval screen. The tunnel
            // (cloudflared, also host-networked) connects from localhost. A
            // reverse proxy elsewhere must be added via ForwardedHeaders:KnownProxies.
            options.KnownNetworks.Clear();
            options.KnownProxies.Clear();
            options.KnownNetworks.Add(new IPNetwork(System.Net.IPAddress.Parse("127.0.0.0"), 8));
            options.KnownNetworks.Add(new IPNetwork(System.Net.IPAddress.IPv6Loopback, 128));
            // A dual-stack listener reports IPv4 loopback as ::ffff:127.x.
            options.KnownNetworks.Add(new IPNetwork(System.Net.IPAddress.Parse("::ffff:127.0.0.0"), 104));
            foreach (string proxy in configuration.GetSection("ForwardedHeaders:KnownProxies").Get<string[]>() ?? [])
            {
                if (System.Net.IPAddress.TryParse(proxy.Trim(), out System.Net.IPAddress? address))
                    options.KnownProxies.Add(address);
            }
        }

        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            // Must be first: reads X-Forwarded-Proto/For headers from reverse proxy so that
            // all subsequent middleware (redirects, HSTS, etc.) use the correct scheme and IP.
            // Without this, Response.Redirect() generates http:// URLs even when the client
            // connected over HTTPS, causing ERR_FR_REDIRECTION_FAILURE in strict HTTPS clients.
            // It also matters for rate limiting: the "login" policy partitions by
            // Connection.RemoteIpAddress, which this middleware rewrites from
            // X-Forwarded-For - without it, every request behind Cloudflare Tunnel would
            // appear to come from the same edge IP and share one rate-limit bucket.
            app.UseForwardedHeaders();

            if (env.IsDevelopment())
            {
                app.UseSwagger();
                app.UseSwaggerUI();
            }

            app.UseResponseCompression();
            //app.UseSerilogRequestLogging();
            // Slow API requests, so "it spins" can be measured instead of guessed
            // at. /api only: OPDS/MCP paths are themselves a credential and must
            // never reach a log, and the query string is left out for the same
            // reason (image tokens).
            ILogger slowLog = app.ApplicationServices.GetRequiredService<ILoggerFactory>().CreateLogger("SlowRequest");
            app.Use(async (context, next) =>
            {
                if (!context.Request.Path.StartsWithSegments("/api"))
                {
                    await next().ConfigureAwait(false);
                    return;
                }
                long started = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    await next().ConfigureAwait(false);
                }
                finally
                {
                    TimeSpan took = System.Diagnostics.Stopwatch.GetElapsedTime(started);
                    if (took.TotalSeconds >= 2)
                        slowLog.LogInformation("Slow request {Method} {Path} -> {Status} in {Seconds:0.0}s{Aborted}",
                            context.Request.Method, context.Request.Path.Value, context.Response.StatusCode, took.TotalSeconds,
                            context.RequestAborted.IsCancellationRequested ? " (client gave up)" : "");
                }
            });
            // Apply CORS policy before other middleware
            app.UseCors();

            // Allow both HTTP and HTTPS - UseHttpsRedirection is conditionally applied
            if (Configuration.GetValue("UseHttpsRedirection", false))
            {
                app.UseHttpsRedirection();
            }

            // The security headers and HSTS come BEFORE static files: placed after
            // them, as they were, they never reached a web page (static files end
            // the request), so /library could be framed by another site and HSTS
            // was never sent at all (review finding 22).
            // Configure HSTS (HTTP Strict Transport Security)
            if (!env.IsDevelopment())
            {
                app.UseHsts(); // Adds HSTS header in production
            }

            // Baseline security response headers. Cheap, broad-coverage hardening that
            // doesn't require any per-endpoint work:
            //   - X-Content-Type-Options: stops the browser from MIME-sniffing a response
            //     into a different type than declared (mitigates some XSS/content-confusion
            //     attacks via uploaded/served files).
            //   - X-Frame-Options / frame-ancestors: stops the app being embedded in a
            //     hidden iframe on another site (clickjacking) now that it's public.
            //   - Referrer-Policy: avoids leaking full URLs (which could include the image
            //     token query string) to third-party sites via the Referer header when a
            //     user clicks an outbound link (e.g. a "view on source site" link).
            app.Use(async (context, next) =>
            {
                context.Response.Headers.Append("X-Content-Type-Options", "nosniff");
                context.Response.Headers.Append("X-Frame-Options", "SAMEORIGIN");
                context.Response.Headers.Append("Referrer-Policy", "strict-origin-when-cross-origin");
                // Disable browser features the app never uses, so a compromised
                // dependency can't silently reach for the camera/mic/geolocation/etc.
                context.Response.Headers.Append("Permissions-Policy",
                    "camera=(), microphone=(), geolocation=(), payment=(), usb=(), magnetometer=(), gyroscope=(), accelerometer=(), interest-cohort=()");
                // Isolate our browsing context from any window that opened us
                // (allow-popups keeps our own same-window OAuth redirect working).
                context.Response.Headers.Append("Cross-Origin-Opener-Policy", "same-origin-allow-popups");
                // Don't leak the server/runtime fingerprint.
                context.Response.Headers.Append("X-Permitted-Cross-Domain-Policies", "none");
                context.Response.Headers.Remove("Server");
                // API responses must never be cached by the browser. Without this, GETs
                // like /api/auth/status and /api/settings have no Cache-Control, so
                // browsers heuristically cache them — a stale response (e.g. captured
                // while the DB was empty: authenticationEnabled=false / setup incomplete)
                // then gets replayed forever, wedging the login flow and re-showing the
                // setup wizard. no-store guarantees the client always sees live auth state.
                if (context.Request.Path.StartsWithSegments("/api"))
                {
                    context.Response.OnStarting(() =>
                    {
                        context.Response.Headers.CacheControl = "no-store, no-cache, must-revalidate";
                        context.Response.Headers.Pragma = "no-cache";
                        return Task.CompletedTask;
                    });
                }
                await next();
            });

            // Configure static file serving with proper MIME types for .txt files
            var provider = new FileExtensionContentTypeProvider();
            // Add or update .txt mapping to ensure react/next.js fragments work
            provider.Mappings[".txt"] = "text/plain; charset=utf-8";

            var webRoot = Path.Combine(EnvironmentSetup.Configuration!["runtimeDirectory"]!, "wwwroot");

            // Static files MUST be registered before UseRouting. The OpdsController defines a
            // catch-all attribute route [HttpGet("/{opdsPath}")] that matches any single-segment
            // URL at the root (e.g. /library, /favicon.ico, /settings). If UseRouting runs first
            // those requests are bound to the OPDS endpoint and never reach UseStaticFiles, which
            // returns 404 because the OPDS user lookup fails.

            // Next.js static export uses trailingSlash routing: /library => wwwroot/library/index.html.
            // UseDefaultFiles only rewrites to index.html when the request path ends with '/'.
            // Without this rewrite, direct navigation to /library, /settings, etc. returns 404
            // because no controller matches and UseStaticFiles can't find a literal file named "library".
            app.Use(async (context, next) =>
            {
                var path = context.Request.Path.Value;
                if (!string.IsNullOrEmpty(path) && path.Length > 1 && !path.EndsWith('/') && !Path.HasExtension(path))
                {
                    var relative = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                    var dirPath = Path.Combine(webRoot, relative);
                    if (Directory.Exists(dirPath))
                    {
                        context.Request.Path = path + "/";
                    }
                }
                // Client-side navigation asks for a route's RSC payload as
                // "<route>.txt", but the same trailingSlash export that puts the HTML
                // at "<route>/index.html" puts the payload at "<route>/index.txt".
                // Nothing served the requested name, so the request fell past the
                // static files into the API pipeline and came back 401 — and a failed
                // payload fetch is rendered by the router as "not found", with no
                // request ever reaching the endpoint the user was actually opening.
                // That is why navigating to the reader from Browse 404'd instantly
                // while a full page load of the same URL worked.
                else if (!string.IsNullOrEmpty(path) && path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                {
                    var relative = path.TrimStart('/').Replace('/', Path.DirectorySeparatorChar);
                    if (!File.Exists(Path.Combine(webRoot, relative)))
                    {
                        string route = path[..^".txt".Length];
                        var candidate = Path.Combine(
                            webRoot, route.TrimStart('/').Replace('/', Path.DirectorySeparatorChar), "index.txt");
                        if (File.Exists(candidate))
                            context.Request.Path = route + "/index.txt";
                    }
                }
                await next();
            });

            // Serve default files (index.html)
            app.UseDefaultFiles(new DefaultFilesOptions
            {
                DefaultFileNames = new List<string> { "index.html" },
                FileProvider = new PhysicalFileProvider(webRoot)
            });

            // Serve static files with custom content type provider
            app.UseStaticFiles(new StaticFileOptions
            {
                ContentTypeProvider = provider,
                ServeUnknownFileTypes = false, // Only serve files with known MIME types for security
                OnPrepareResponse = context =>
                {
                    // Add caching headers for static files
                    var headers = context.Context.Response.Headers;

                    // HTML entry points (index.html, library/index.html, ...) aren't
                    // content-hashed and change on every deploy — always revalidate with the
                    // server instead of letting the browser keep serving a stale page (and its
                    // stale JS) for up to a day after a redeploy.
                    if (context.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
                    {
                        headers.CacheControl = "no-store, no-cache, must-revalidate";
                    }
                    // Service worker + manifest control the PWA update cycle — a cached
                    // copy here delays every future frontend update reaching clients.
                    else if (context.File.Name.Equals("sw.js", StringComparison.OrdinalIgnoreCase)
                             || context.File.Name.EndsWith(".webmanifest", StringComparison.OrdinalIgnoreCase))
                    {
                        headers.CacheControl = "no-cache";
                    }
                    // Next.js content-hashes filenames under _next/static/, so a cached copy
                    // can never go stale — safe to cache aggressively and mark immutable.
                    else if (context.Context.Request.Path.Value?.Contains("/_next/static/", StringComparison.OrdinalIgnoreCase) == true)
                    {
                        headers.CacheControl = "public, max-age=31536000, immutable"; // 1 year
                    }
                    // Cache .txt files for a shorter period (1 hour) since they might change more frequently
                    else if (context.File.Name.EndsWith(".txt", StringComparison.OrdinalIgnoreCase))
                    {
                        headers.CacheControl = "public, max-age=3600"; // 1 hour
                    }
                    // Cache other static files for longer (1 day)
                    else
                    {
                        headers.CacheControl = "public, max-age=86400"; // 24 hours
                    }
                }
            });

            // Order matters for the following middleware
            app.UseRouting();

            // Must come after UseRouting (so [EnableRateLimiting] endpoint metadata is
            // available) and before UseAuthMiddleware/UseEndpoints (so a rate-limited
            // request never reaches the login handler at all).
            app.UseRateLimiter();

            // Auth middleware - after routing, before endpoints
            app.UseAuthMiddleware();

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapGet("/", context =>
                {
                    // Trailing slash matches Next.js static export convention and lets
                    // UseDefaultFiles serve wwwroot/library/index.html directly.
                    context.Response.Redirect("/library/", permanent: false); // 302 Temporary
                    return Task.CompletedTask;
                });
                endpoints.MapControllers();
                endpoints.MapHub<ProgressHub>("/progress");
            });

            Logger.LogInformation("Initializing Complete.");
        }
    }
    /*
    public sealed class RequestLoggingMiddleware
    {
        private readonly RequestDelegate _next;
        private readonly ILogger<RequestLoggingMiddleware> _logger;

        public RequestLoggingMiddleware(
            RequestDelegate next,
            ILogger<RequestLoggingMiddleware> logger)
        {
            _next = next;
            _logger = logger;
        }

        public async Task Invoke(HttpContext context)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var request = context.Request;

            // RemoteIpAddress, not the raw header: UseForwardedHeaders has already
            // applied X-Forwarded-For when (and only when) a trusted proxy sent it.
            var clientIp = context.Connection.RemoteIpAddress?.ToString();

            var correlationId =
                context.TraceIdentifier;

            using var scope = _logger.BeginScope(new Dictionary<string, object?>
            {
                ["TraceId"] = correlationId,
                ["ClientIp"] = clientIp,
                ["Path"] = request.Path.Value,
                ["Method"] = request.Method
            });

            try
            {
                await _next(context);

                sw.Stop();

                _logger.LogInformation(
                    "HTTP {Method} {Path}{QueryString} responded {StatusCode} in {ElapsedMs} ms from {ClientIp}",
                    request.Method,
                    request.Path,
                    request.QueryString,
                    context.Response.StatusCode,
                    sw.ElapsedMilliseconds,
                    clientIp);
            }
            catch (Exception ex)
            {
                sw.Stop();

                _logger.LogError(
                    ex,
                    "HTTP {Method} {Path}{QueryString} failed after {ElapsedMs} ms from {ClientIp}",
                    request.Method,
                    request.Path,
                    request.QueryString,
                    sw.ElapsedMilliseconds,
                    clientIp);

                throw;
            }
        }
    }**/
}
