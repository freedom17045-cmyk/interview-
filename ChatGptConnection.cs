using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DevAssist.Native;

public sealed class ChatGptConnection
{
    private const string Issuer = "https://auth.openai.com";
    private const string AuthorizeEndpoint = Issuer + "/api/accounts/authorize";
    private const string TokenEndpoint = Issuer + "/api/accounts/oauth/token";
    private const string ApiBase = "https://api.openai.com/v1/";
    private const string Resource = "https://api.openai.com/v1";
    private const int CallbackPort = 1455;
    private static readonly HttpClient Http = new();
    private readonly string _dataFolder =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "InterviewCoder");
    private readonly string _credentialFile;
    private Credential? _credential;

    public ChatGptConnection()
    {
        Directory.CreateDirectory(_dataFolder);
        _credentialFile = Path.Combine(_dataFolder, "chatgpt-connection.dat");
        _credential = LoadCredential();
    }

    public bool IsConnected => _credential is not null &&
        _credential.Scopes.Contains("chatgpt.tokens.use.direct");

    public string Status => IsConnected
        ? $"Connected to ChatGPT ({_credential!.Email ?? "account"})"
        : "Not connected to ChatGPT";

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        using var listener = new HttpListener();
        var callbackUri = $"http://127.0.0.1:{CallbackPort}/auth/callback";
        listener.Prefixes.Add($"http://127.0.0.1:{CallbackPort}/auth/");
        listener.Start();

        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var nonce = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var hostId = LoadOrCreateHostId();

        var query = new Dictionary<string, string>
        {
            ["client_id"] = "dynamic_agent_client",
            ["agent_name_hint"] = "DevAssist",
            ["ext_agent_host_id"] = hostId,
            ["response_type"] = "code",
            ["redirect_uri"] = callbackUri,
            ["scope"] = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct",
            ["resource"] = Resource,
            ["state"] = state,
            ["nonce"] = nonce,
            ["code_challenge_method"] = "S256",
            ["code_challenge"] = challenge
        };
        var url = AuthorizeEndpoint + "?" + string.Join("&",
            query.Select(kv => Uri.EscapeDataString(kv.Key) + "=" + Uri.EscapeDataString(kv.Value)));

        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });

        var context = await listener.GetContextAsync().WaitAsync(TimeSpan.FromMinutes(5), cancellationToken);
        var response = context.Response;
        string? code = null;
        string? issuedClientId = null;
        try
        {
            var q = context.Request.QueryString;
            if (!string.Equals(q["state"], state, StringComparison.Ordinal))
                throw new InvalidOperationException("The sign-in response did not match this request.");
            if (!string.IsNullOrEmpty(q["error"]))
                throw new InvalidOperationException(q["error"] == "access_denied"
                    ? "ChatGPT plan access was not approved."
                    : "ChatGPT sign-in failed: " + q["error"]);
            code = q["code"];
            issuedClientId = q["client_id"];
            if (string.IsNullOrWhiteSpace(code) || string.IsNullOrWhiteSpace(issuedClientId))
                throw new InvalidOperationException("The sign-in callback was incomplete.");

            var html = "<!doctype html><html><body style='font-family:Segoe UI;background:#171717;color:#eee;padding:40px'><h2>ChatGPT connected</h2><p>You can close this tab and return to DevAssist.</p></body></html>";
            var bytes = Encoding.UTF8.GetBytes(html);
            response.ContentType = "text/html; charset=utf-8";
            response.ContentLength64 = bytes.Length;
            await response.OutputStream.WriteAsync(bytes, cancellationToken);
        }
        finally { response.Close(); }

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
        tokenRequest.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = issuedClientId!,
            ["code"] = code!,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = callbackUri,
            ["resource"] = Resource
        });
        using var tokenResponse = await Http.SendAsync(tokenRequest, cancellationToken);
        var tokenJson = await tokenResponse.Content.ReadAsStringAsync(cancellationToken);
        tokenResponse.EnsureSuccessStatusCode();

        using var doc = JsonDocument.Parse(tokenJson);
        var root = doc.RootElement;
        var idToken = root.GetProperty("id_token").GetString()!;
        var accessToken = root.GetProperty("access_token").GetString()!;
        var refreshToken = root.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        var granted = root.TryGetProperty("scope", out var scope) ? scope.GetString() ?? "" : "";
        var scopes = granted.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);

        await ValidateIdTokenAsync(idToken, issuedClientId!, nonce, cancellationToken);
        if (!scopes.Contains("chatgpt.tokens.use.direct"))
            throw new InvalidOperationException("Sign-in succeeded, but permission to use your ChatGPT plan was not granted.");

        var email = ReadJwtClaim(idToken, "email");
        var expiry = DateTimeOffset.UtcNow.AddSeconds(root.TryGetProperty("expires_in", out var exp) ? exp.GetInt32() : 3600);
        _credential = new Credential
        {
            ClientId = issuedClientId!,
            HostId = hostId,
            IdToken = idToken,
            AccessToken = accessToken,
            RefreshToken = refreshToken,
            Email = email,
            ExpiresAt = expiry,
            Scopes = scopes
        };
        SaveCredential(_credential);
    }

    public sealed record ConversationMessage(string Role, string Content);

    public Task<string> SendPromptAsync(string prompt, IReadOnlyList<string>? imagePaths = null,
        CancellationToken cancellationToken = default, Action<string>? onTextDelta = null)
    {
        return SendConversationAsync(
            new[] { new ConversationMessage("user", prompt) },
            imagePaths,
            cancellationToken,
            onTextDelta);
    }

    /// <summary>
    /// Sends the supplied conversation history to the Responses API. Images are attached
    /// to the first user message so follow-up questions retain the screenshot context.
    /// </summary>
    public async Task<string> SendConversationAsync(
        IReadOnlyList<ConversationMessage> messages,
        IReadOnlyList<string>? imagePaths = null,
        CancellationToken cancellationToken = default,
        Action<string>? onTextDelta = null)
    {
        if (!IsConnected) throw new InvalidOperationException("Connect ChatGPT first.");
        if (messages is null || messages.Count == 0)
            throw new ArgumentException("At least one conversation message is required.", nameof(messages));

        await EnsureFreshTokenAsync(cancellationToken);

        var validImages = imagePaths?
            .Where(path => !string.IsNullOrWhiteSpace(path) && File.Exists(path))
            .Take(5)
            .ToList() ?? new List<string>();

        var input = new List<object>();
        var firstUserMessageHandled = false;

        foreach (var message in messages)
        {
            var role = string.Equals(message.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                ? "assistant"
                : "user";

            if (role == "user" && !firstUserMessageHandled)
            {
                firstUserMessageHandled = true;

                if (validImages.Count > 0)
                {
                    var content = new List<object>
                    {
                        new { type = "input_text", text = message.Content }
                    };

                    foreach (var path in validImages)
                    {
                        var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
                        var data = Convert.ToBase64String(bytes);
                        content.Add(new { type = "input_image", image_url = "data:image/png;base64," + data });
                    }

                    input.Add(new { role, content });
                    continue;
                }
            }

            input.Add(new { role, content = message.Content });
        }

        var model = await GetPreferredModelAsync(cancellationToken);
        var payload = JsonSerializer.Serialize(new
        {
            model,
            input,
            store = false,
            stream = true
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(ApiBase), "responses"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _credential!.AccessToken);
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var output = new StringBuilder();
        string? line;

        while ((line = await reader.ReadLineAsync(cancellationToken)) is not null)
        {
            if (!line.StartsWith("data: ", StringComparison.Ordinal)) continue;

            var data = line[6..];
            if (data == "[DONE]") break;

            try
            {
                using var evt = JsonDocument.Parse(data);
                var type = evt.RootElement.TryGetProperty("type", out var t) ? t.GetString() : null;

                if (type == "response.output_text.delta" &&
                    evt.RootElement.TryGetProperty("delta", out var delta))
                {
                    var textDelta = delta.GetString() ?? string.Empty;
                    output.Append(textDelta);
                    if (textDelta.Length > 0) onTextDelta?.Invoke(textDelta);
                }
                else if (type == "response.failed")
                {
                    throw new InvalidOperationException("ChatGPT could not complete the request.");
                }
            }
            catch (JsonException) { }
        }

        response.EnsureSuccessStatusCode();
        return output.ToString();
    }

    private async Task<string> GetPreferredModelAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(new Uri(ApiBase), "models"));
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _credential!.AccessToken);
        using var response = await Http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(body);
        if (doc.RootElement.TryGetProperty("models", out var models))
        {
            foreach (var model in models.EnumerateArray())
            {
                if (model.TryGetProperty("visibility", out var visibility) &&
                    visibility.GetString() == "list" &&
                    model.TryGetProperty("slug", out var slug))
                    return slug.GetString()!;
            }
        }
        throw new InvalidOperationException("No ChatGPT-plan models are currently available for this account.");
    }

    private async Task EnsureFreshTokenAsync(CancellationToken ct)
    {
        if (_credential is null) throw new InvalidOperationException("Connect ChatGPT first.");
        if (_credential.ExpiresAt > DateTimeOffset.UtcNow.AddMinutes(2)) return;
        if (string.IsNullOrWhiteSpace(_credential.RefreshToken))
            throw new InvalidOperationException("Your ChatGPT connection expired. Connect again.");

        using var request = new HttpRequestMessage(HttpMethod.Post, TokenEndpoint);
        request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = _credential.ClientId,
            ["refresh_token"] = _credential.RefreshToken,
            ["resource"] = Resource
        });
        using var response = await Http.SendAsync(request, ct);
        var body = await response.Content.ReadAsStringAsync(ct);
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(body);
        var r = doc.RootElement;
        _credential.AccessToken = r.GetProperty("access_token").GetString()!;
        if (r.TryGetProperty("refresh_token", out var refresh)) _credential.RefreshToken = refresh.GetString();
        if (r.TryGetProperty("expires_in", out var expires))
            _credential.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(expires.GetInt32());
        if (r.TryGetProperty("scope", out var scope))
            _credential.Scopes = scope.GetString()!.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        SaveCredential(_credential);
    }

    private static async Task ValidateIdTokenAsync(string token, string clientId, string nonce, CancellationToken ct)
    {
        var manager = new ConfigurationManager<OpenIdConnectConfiguration>(
            Issuer + "/.well-known/openid-configuration",
            new OpenIdConnectConfigurationRetriever(),
            new HttpDocumentRetriever { RequireHttps = true });
        var config = await manager.GetConfigurationAsync(ct);
        var handler = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler();
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = Issuer,
            ValidateAudience = true,
            ValidAudience = clientId,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKeys = config.SigningKeys,
            ClockSkew = TimeSpan.FromMinutes(2)
        };
        var principal = handler.ValidateToken(token, parameters, out _);
        if (!string.Equals(principal.FindFirst("nonce")?.Value, nonce, StringComparison.Ordinal))
            throw new InvalidOperationException("ChatGPT sign-in nonce validation failed.");
    }

    private static string? ReadJwtClaim(string token, string name)
    {
        var jwt = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(token);
        return jwt.Claims.FirstOrDefault(c => c.Type == name)?.Value;
    }

    private string LoadOrCreateHostId()
    {
        var path = Path.Combine(_dataFolder, "host-id.txt");
        if (File.Exists(path)) return File.ReadAllText(path).Trim();
        var id = "urn:uuid:" + Guid.NewGuid();
        File.WriteAllText(path, id);
        return id;
    }

    private Credential? LoadCredential()
    {
        try
        {
            if (!File.Exists(_credentialFile)) return null;
            var protectedBytes = File.ReadAllBytes(_credentialFile);
            var json = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Credential>(json);
        }
        catch { return null; }
    }

    private void SaveCredential(Credential credential)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(credential);
        var protectedBytes = ProtectedData.Protect(json, null, DataProtectionScope.CurrentUser);
        var temp = _credentialFile + ".tmp";
        File.WriteAllBytes(temp, protectedBytes);
        File.Move(temp, _credentialFile, true);
    }

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class Credential
    {
        public string ClientId { get; set; } = "";
        public string HostId { get; set; } = "";
        public string IdToken { get; set; } = "";
        public string AccessToken { get; set; } = "";
        public string? RefreshToken { get; set; }
        public string? Email { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }
        public HashSet<string> Scopes { get; set; } = new(StringComparer.Ordinal);
    }
}
