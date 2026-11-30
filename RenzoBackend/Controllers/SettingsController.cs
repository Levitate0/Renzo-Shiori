
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;
using System.ComponentModel.DataAnnotations;
using RenzoBackend.Data;
using RenzoBackend.Models.Database;
using RenzoBackend.Services.Settings;
using RenzoBackend.Models.Dto;
using RenzoBackend.Models.Enums;
using RenzoBackend.Services.Auth;
using Microsoft.EntityFrameworkCore;

namespace RenzoBackend.Controllers
{
    /// <summary>
    /// Response DTO for settings update, may include a set-password redirect URL
    /// when authentication is enabled but the current user has no password set.
    /// </summary>
    public class SettingsUpdateResponseDto
    {
        [JsonPropertyName("message")]
        public string Message { get; set; } = "Settings saved successfully";

        [JsonPropertyName("setPasswordUrl")]
        public string? SetPasswordUrl { get; set; }
    }

    /// <summary>
    /// Controller for managing application settings
    /// </summary>
    [ApiController]
    [Route("api/settings")]
    [Produces("application/json")]
    public class SettingsController : ControllerBase
    {
        private readonly SettingsService _settingsService;
        private readonly UserContentPreferencesService _contentPrefs;
        private readonly AppDbContext _db;
        private readonly UserInviteService _userInviteService;
        private readonly EmailService _emailService;
        private readonly ILogger<SettingsController> _logger;

        public SettingsController(
            SettingsService settingsService,
            UserContentPreferencesService contentPrefs,
            AppDbContext db,
            UserInviteService userInviteService,
            EmailService emailService,
            ILogger<SettingsController> logger)
        {
            _settingsService = settingsService;
            _contentPrefs = contentPrefs;
            _db = db;
            _userInviteService = userInviteService;
            _emailService = emailService;
            _logger = logger;
        }

        private bool TryGetUserId(out Guid userId)
        {
            if (HttpContext.Items["User"] is Models.Database.UserEntity user)
            {
                userId = user.Id;
                return true;
            }
            userId = Guid.Empty;
            return false;
        }

        /// <summary>
        /// GET /api/settings/content-preferences
        /// The CALLING user's content preferences, with anything they have not
        /// set filled in from the server defaults — so this always answers with
        /// the values actually in force for them, never a half-empty object the
        /// caller has to merge itself.
        /// </summary>
        [HttpGet("content-preferences")]
        [ProducesResponseType(typeof(ContentPreferencesDto), 200)]
        public async Task<ActionResult<ContentPreferencesDto>> GetContentPreferences(CancellationToken token = default)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized();

            ContentPreferences p = await _contentPrefs.ForUserAsync(userId, token).ConfigureAwait(false);
            return Ok(new ContentPreferencesDto
            {
                PreferredLanguages = p.PreferredLanguages,
                NsfwVisibility = p.NsfwVisibility,
                DownloadAllChapters = p.DownloadAllChapters,
            });
        }

        /// <summary>
        /// PUT /api/settings/content-preferences
        /// Saves the CALLING user's content preferences. These are personal —
        /// no permission level is involved, and one user's choice never changes
        /// what anyone else sees.
        /// </summary>
        [HttpPut("content-preferences")]
        [ProducesResponseType(typeof(ContentPreferencesDto), 200)]
        public async Task<ActionResult<ContentPreferencesDto>> PutContentPreferences(
            [FromBody] ContentPreferencesDto body, CancellationToken token = default)
        {
            if (!TryGetUserId(out var userId))
                return Unauthorized();

            await _contentPrefs.SaveChangedAsync(userId, body.PreferredLanguages, body.NsfwVisibility,
                body.DownloadAllChapters, token).ConfigureAwait(false);

            ContentPreferences p = await _contentPrefs.ForUserAsync(userId, token).ConfigureAwait(false);
            return Ok(new ContentPreferencesDto
            {
                PreferredLanguages = p.PreferredLanguages,
                NsfwVisibility = p.NsfwVisibility,
                DownloadAllChapters = p.DownloadAllChapters,
            });
        }

        /// <summary>
        /// Gets the current application settings.
        /// Open to every signed-in user on purpose — the web and Hub read the
        /// categories, languages, NSFW default and more from here on non-owner
        /// screens — so stored passwords are blanked (see SettingsDto.WithoutSecrets).
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>The current settings.</returns>
        /// <response code="200">Returns the current settings</response>
        /// <response code="500">If an error occurs while retrieving settings</response>
        [HttpGet]
        [ProducesResponseType(typeof(SettingsDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(object), StatusCodes.Status500InternalServerError)]
        public async Task<ActionResult<SettingsDto>> GetAsync(CancellationToken token = default)
        {
            try
            {
                var settings = await _settingsService.GetSettingsAsync(token).ConfigureAwait(false);
                // No user = sign-in off, where everyone is treated as the Owner.
                bool owner = HttpContext.Items["User"] is UserEntity u ? u.Level == UserLevel.Owner : HttpContext.Items["AuthEnabled"] is not true;
                return Ok(owner ? settings.WithoutSecrets() : settings.WithoutInfrastructure());
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving settings");
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = "An error occurred while retrieving settings" });
            }
        }

        /// <summary>
        /// Gets the available languages from all sources.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Array of language codes supported by sources.</returns>
        /// <response code="200">Returns the available languages</response>
        /// <response code="500">If an error occurs while retrieving languages</response>
        [HttpGet("languages")]
        [ProducesResponseType(typeof(string[]), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(object), StatusCodes.Status500InternalServerError)]
        public async Task<ActionResult<string[]>> GetAvailableLanguagesAsync(CancellationToken token = default)
        {
            try
            {
                var languages = await _settingsService.GetAvailableLanguagesAsync(token).ConfigureAwait(false);
                return Ok(languages);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error retrieving available languages");
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = "An error occurred while retrieving available languages" });
            }
        }

        /// <summary>
        /// Updates application settings.
        /// </summary>
        /// <param name="settings">The settings to update.</param>
        /// <param name="token">Cancellation token.</param>
        /// <returns>Status of the update operation.</returns>
        /// <response code="200">Settings updated successfully</response>
        /// <response code="400">If the settings are invalid</response>
        /// <response code="500">If an error occurs during update</response>
        [HttpPut]
        [RequireUserLevel(UserLevel.Owner)]
        [ProducesResponseType(typeof(SettingsUpdateResponseDto), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
        [ProducesResponseType(typeof(object), StatusCodes.Status500InternalServerError)]
        public async Task<ActionResult<SettingsUpdateResponseDto>> UpdateAsync([FromBody][Required] SettingsDto settings, CancellationToken token = default)
        {
            if (!ModelState.IsValid)
            {
                return BadRequest(new { errors = ModelState });
            }

            try
            {
                // Get the current settings before saving to detect if auth is being enabled
                var currentSettings = await _settingsService.GetSettingsAsync(token).ConfigureAwait(false);
                bool authWasEnabled = currentSettings.AuthenticationEnabled;
                bool authNowEnabled = settings.AuthenticationEnabled;

                // The client only ever saw blank passwords; blank means "unchanged".
                settings.KeepStoredSecrets(currentSettings);

                // Save the new settings first
                await _settingsService.SaveSettingsAsync(settings, false, token).ConfigureAwait(false);

                var response = new SettingsUpdateResponseDto();

                // If auth is being enabled now (was disabled before), check if current user needs a password
                if (!authWasEnabled && authNowEnabled)
                {
                    UserEntity? user = HttpContext.Items["User"] as UserEntity;

                    if (user != null && string.IsNullOrWhiteSpace(user.PasswordHash))
                    {
                        // User has no password — generate a set-password token and URL.
                        // The raw token goes in the link; the entity stores only its hash.
                        string rawSetToken = _userInviteService.GeneratePasswordSetToken(user);
                        // The user entity was originally loaded by the AuthMiddleware's scoped DbContext,
                        // not this controller's _db, so we must explicitly attach it for tracking.
                        _db.Entry(user).State = EntityState.Modified;
                        await _db.SaveChangesAsync(token).ConfigureAwait(false);

                        string cleanDomain = Services.Settings.InviteUrlResolver.ResolveBaseUrl(settings, Request);
                        response.SetPasswordUrl = $"{cleanDomain}/auth/set-password?username={Uri.EscapeDataString(user.Username)}&token={rawSetToken}";
                        response.Message = "Authentication enabled. You must set a password to log in.";
                    }
                }

                return Ok(response);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error updating settings");
                return StatusCode(StatusCodes.Status500InternalServerError, new { error = "An error occurred while updating settings" });
            }
        }

        /// <summary>
        /// PUT /api/settings/categories/order — reorders the categorized-folder categories without
        /// a full settings save, for the drag handles in the series page's Category picker. The
        /// body is every saved category in the new order; a different set answers 409 (the list
        /// changed elsewhere) and the caller reloads. The order is the one the library filter, the
        /// Category picker and Settings show.
        /// </summary>
        [HttpPut("categories/order")]
        [RequireUserLevel(UserLevel.Owner)]
        [ProducesResponseType(typeof(string[]), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(object), StatusCodes.Status409Conflict)]
        public async Task<ActionResult<string[]>> ReorderCategoriesAsync([FromBody][Required] string[] order, CancellationToken token = default)
        {
            if (!await _settingsService.SaveCategoryOrderAsync(order, token).ConfigureAwait(false))
                return Conflict(new { error = "The categories changed since this list was loaded. Reload and try again." });
            return Ok(order);
        }

        /// <summary>
        /// Sends a test email through the configured SMTP relay so the owner can
        /// verify their settings (and diagnose provider/ISP issues) before relying
        /// on password-reset emails.
        /// </summary>
        /// <param name="request">Target address for the test message.</param>
        /// <param name="token">Cancellation token.</param>
        [HttpPost("test-email")]
        [RequireUserLevel(UserLevel.Owner)]
        [ProducesResponseType(typeof(object), StatusCodes.Status200OK)]
        [ProducesResponseType(typeof(object), StatusCodes.Status400BadRequest)]
        public async Task<ActionResult> SendTestEmailAsync([FromBody] TestEmailRequestDto request, CancellationToken token = default)
        {
            if (string.IsNullOrWhiteSpace(request.To) ||
                !System.Net.Mail.MailAddress.TryCreate(request.To.Trim(), out _))
            {
                return BadRequest(new { error = "Enter a valid destination email address." });
            }

            string? error = await _emailService.SendAsync(
                request.To.Trim(),
                "Renzo Shiori test email",
                "This is a test email from your Renzo Shiori server. If you are reading this, SMTP is configured correctly.",
                token).ConfigureAwait(false);

            if (error != null)
                return BadRequest(new { error });
            return Ok(new { success = true, message = $"Test email sent to {request.To.Trim()}." });
        }
    }

    /// <summary>
    /// Request body for the SMTP test-email endpoint.
    /// </summary>
    public class TestEmailRequestDto
    {
        [JsonPropertyName("to")]
        public string To { get; set; } = string.Empty;
    }
}