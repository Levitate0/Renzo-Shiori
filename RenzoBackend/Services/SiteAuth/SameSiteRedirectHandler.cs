using System.Net;

namespace RenzoBackend.Services.SiteAuth;

/// <summary>
/// Follows redirects for a login POST the way a browser does, except that a
/// 307/308 (which resends the body, so the password) is only followed to the
/// starting host or a subdomain of it. 301/302/303 turn the request into a GET
/// without its body, so they may go anywhere. Never to plain http. The inner
/// handler must have AllowAutoRedirect = false.
/// </summary>
public sealed class SameSiteRedirectHandler(HttpMessageHandler inner) : DelegatingHandler(inner)
{
    private const int MaxHops = 10;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        string site = request.RequestUri!.Host;
        HttpResponseMessage resp = await base.SendAsync(request, token).ConfigureAwait(false);
        for (int hop = 0; hop < MaxHops; hop++)
        {
            int code = (int)resp.StatusCode;
            if (code is not (301 or 302 or 303 or 307 or 308) || resp.Headers.Location is not { } loc)
                return resp;
            var next = new Uri(request.RequestUri!, loc);
            bool keepsBody = code is 307 or 308;
            if (next.Scheme != Uri.UriSchemeHttps || (keepsBody && !SameSite(next.Host, site)))
                return resp; // the caller sees the redirect and treats it as a failed login
            var follow = new HttpRequestMessage(keepsBody || request.Method == HttpMethod.Get ? request.Method : HttpMethod.Get, next);
            if (keepsBody) follow.Content = request.Content;
            foreach (var h in request.Headers)
                if (!h.Key.Equals("Authorization", StringComparison.OrdinalIgnoreCase))
                    follow.Headers.TryAddWithoutValidation(h.Key, h.Value);
            resp.Dispose();
            request = follow;
            resp = await base.SendAsync(request, token).ConfigureAwait(false);
        }
        return resp;
    }

    /// <summary>The host itself or a subdomain of it, "www." ignored.</summary>
    internal static bool SameSite(string host, string site)
    {
        string h = host.ToLowerInvariant(), b = site.ToLowerInvariant();
        if (b.StartsWith("www.")) b = b[4..];
        return h == b || h.EndsWith("." + b, StringComparison.Ordinal);
    }
}
