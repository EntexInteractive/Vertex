// Copyright 2026 Entex Interactive

using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Vertex.Mirror.Git
{
    /// <summary>
    /// The mirror's GitHub App: a dedicated identity on GitHub (the App's bot, e.g. <c>vertex[bot]</c>) that pushes,
    /// comments and labels, instead of a person's account. It signs a short JWT with the App's private key, trades it
    /// for an installation token for the repository, and renews that token before it expires (they last an hour).
    /// </summary>
    public sealed class GitHubApp : IGitCredentials, IDisposable
    {
        private static readonly TimeSpan RenewBefore = TimeSpan.FromMinutes(10);

        private readonly long _appId;
        private readonly RSA _key;
        private readonly GitHubRepository _repository;
        private readonly HttpClient _http;
        private readonly SemaphoreSlim _gate = new(1, 1);
        private string? _token;
        private DateTimeOffset _expires;
        private long? _installation;
        private (string Name, string Email)? _identity;

        public GitHubApp(long appId, string keyPath, GitHubRepository repository, string apiBase)
        {
            _appId = appId;
            _repository = repository;
            _key = RSA.Create();
            try
            {
                _key.ImportFromPem(File.ReadAllText(keyPath));
            }
            catch (Exception ex) when (ex is ArgumentException or CryptographicException)
            {
                throw new MirrorSetupException($"{MirrorSettings.GitHubAppKeyVariable} ('{keyPath}') isn't a private key in PEM format: {ex.Message}. " +
                                               "Generate one on the GitHub App's settings page and point the variable at the downloaded .pem file.");
            }

            _http = new HttpClient { BaseAddress = new Uri(apiBase + "/"), Timeout = TimeSpan.FromSeconds(60) };
            _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("vertex-mirror", "1.0"));
            _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
            _http.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
        }

        public GitHubRepository Repository => _repository;

        public async Task<IReadOnlyDictionary<string, string>> GetEnvironmentAsync(CancellationToken ct)
        {
            return TokenCredentials.HeaderEnvironment("x-access-token", await GetTokenAsync(ct));
        }

        public async Task<(string Name, string Email)?> GetIdentityAsync(CancellationToken ct)
        {
            if (_identity is not null) return _identity;

            // The bot is <slug>[bot]; GitHub links commits to it by its no-reply address with the bot user's id.
            AppInfo app = await SendAsync<AppInfo>(HttpMethod.Get, "app", null, Jwt(), ct);
            string login = app.Slug + "[bot]";
            UserInfo user = await SendAsync<UserInfo>(HttpMethod.Get, $"users/{Uri.EscapeDataString(login)}", null, await GetTokenAsync(ct), ct);
            _identity = (login, $"{user.Id}+{login}@users.noreply.github.com");
            return _identity;
        }

        /// <summary>
        /// Sends an API call as the installation.
        /// </summary>
        public async Task<T> CallAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
        {
            return await SendAsync<T>(method, path, body, await GetTokenAsync(ct), ct);
        }

        /// <summary>
        /// Sends an API call as the installation, ignoring the answer. A 404 counts as done when <paramref name="missingIsFine"/>.
        /// </summary>
        public async Task CallAsync(HttpMethod method, string path, object? body, CancellationToken ct, bool missingIsFine = false)
        {
            using HttpRequestMessage request = Request(method, path, body, await GetTokenAsync(ct));
            using HttpResponseMessage response = await _http.SendAsync(request, ct);
            if (missingIsFine && response.StatusCode == HttpStatusCode.NotFound) return;
            await EnsureSuccessAsync(response, method, path, ct);
        }

        private async Task<string> GetTokenAsync(CancellationToken ct)
        {
            if (_token is not null && DateTimeOffset.UtcNow < _expires - RenewBefore) return _token;
            await _gate.WaitAsync(ct);
            try
            {
                if (_token is not null && DateTimeOffset.UtcNow < _expires - RenewBefore) return _token;
                string jwt = Jwt();
                if (_installation is null)
                {
                    try
                    {
                        _installation = (await SendAsync<Installation>(HttpMethod.Get, $"repos/{_repository.Owner}/{_repository.Name}/installation", null, jwt, ct)).Id;
                    }
                    catch (GitHubException ex) when (ex.Status is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized)
                    {
                        throw new MirrorSetupException($"GitHub App {_appId} isn't installed on {_repository.Owner}/{_repository.Name} ({ex.Message}). Install it from the App's " +
                                                       $"page (Install App), with access to that repository, and check {MirrorSettings.GitHubAppIdVariable} and {MirrorSettings.GitHubAppKeyVariable}.");
                    }
                }

                AccessToken token = await SendAsync<AccessToken>(HttpMethod.Post, $"app/installations/{_installation}/access_tokens", null, jwt, ct);
                _token = token.Token;
                _expires = token.ExpiresAt;
                return _token;
            }
            finally
            {
                _gate.Release();
            }
        }

        /// <summary>
        /// The App's own credential: a JWT valid for 9 minutes (GitHub allows 10), dated a minute back for clock skew.
        /// </summary>
        private string Jwt()
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string header = Base64Url("""{"alg":"RS256","typ":"JWT"}"""u8);
            string payload = Base64Url(Encoding.UTF8.GetBytes($"{{\"iat\":{now - 60},\"exp\":{now + 540},\"iss\":\"{_appId.ToString(CultureInfo.InvariantCulture)}\"}}"));
            byte[] signature = _key.SignData(Encoding.ASCII.GetBytes($"{header}.{payload}"), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            return $"{header}.{payload}.{Base64Url(signature)}";
        }

        private static string Base64Url(ReadOnlySpan<byte> bytes)
        {
            return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }

        private async Task<T> SendAsync<T>(HttpMethod method, string path, object? body, string credential, CancellationToken ct)
        {
            using HttpRequestMessage request = Request(method, path, body, credential);
            using HttpResponseMessage response = await _http.SendAsync(request, ct);
            await EnsureSuccessAsync(response, method, path, ct);
            return await response.Content.ReadFromJsonAsync<T>(ct) ?? throw new GitHubException(response.StatusCode, $"GitHub sent an empty answer to {method} {path}.");
        }

        private static HttpRequestMessage Request(HttpMethod method, string path, object? body, string credential)
        {
            HttpRequestMessage request = new(method, path);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            if (body is not null) request.Content = JsonContent.Create(body);
            return request;
        }

        private static async Task EnsureSuccessAsync(HttpResponseMessage response, HttpMethod method, string path, CancellationToken ct)
        {
            if (response.IsSuccessStatusCode) return;
            string text = await response.Content.ReadAsStringAsync(ct);
            string message = text;
            try
            {
                using JsonDocument json = JsonDocument.Parse(text);
                if (json.RootElement.TryGetProperty("message", out JsonElement m)) message = m.GetString() ?? text;
            }
            catch (JsonException)
            {
                // Not JSON: keep the text.
            }

            throw new GitHubException(response.StatusCode, $"GitHub answered {method} {path} with {(int)response.StatusCode}: {message}");
        }

        public void Dispose()
        {
            _http.Dispose();
            _key.Dispose();
            _gate.Dispose();
        }

        private sealed record AppInfo([property: JsonPropertyName("slug")] string Slug);

        private sealed record UserInfo([property: JsonPropertyName("id")] long Id);

        private sealed record Installation([property: JsonPropertyName("id")] long Id);

        private sealed record AccessToken([property: JsonPropertyName("token")] string Token, [property: JsonPropertyName("expires_at")] DateTimeOffset ExpiresAt);
    }

    /// <summary>
    /// GitHub refused an API call.
    /// </summary>
    public sealed class GitHubException(HttpStatusCode status, string message) : Exception(message)
    {
        public HttpStatusCode Status { get; } = status;
    }
}
