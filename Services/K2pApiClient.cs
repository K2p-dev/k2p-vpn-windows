using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using K2pVpnWindows.Config;
using K2pVpnWindows.Models;

namespace K2pVpnWindows.Services;

public sealed class K2pApiClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver()
    };

    // Single pooled SocketsHttpHandler shared across the application lifetime
    private static readonly SocketsHttpHandler SharedHandler = new()
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        MaxConnectionsPerServer = 8,
        AutomaticDecompression = DecompressionMethods.All,
        SslOptions = new SslClientAuthenticationOptions
        {
            EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
        }
    };

    private static readonly HttpClient ApiHttp = new(SharedHandler, disposeHandler: false)
    {
        BaseAddress = new Uri(AppConfig.ApiBaseUrl.TrimEnd('/') + "/"),
        Timeout = TimeSpan.FromSeconds(25),
        DefaultRequestVersion = HttpVersion.Version11,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
    };

    private static readonly HttpClient PublicHttp = new(SharedHandler, disposeHandler: false)
    {
        Timeout = TimeSpan.FromSeconds(30),
        DefaultRequestVersion = HttpVersion.Version11,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact
    };

    static K2pApiClient()
    {
        PublicHttp.DefaultRequestHeaders.UserAgent.ParseAdd("K2P-VPN-Windows/0.2.0");
    }

    private readonly SettingsStorageService _storage;

    public event Action<string>? SessionRevoked;

    public K2pApiClient(SettingsStorageService storage)
    {
        _storage = storage;
    }

    private static bool IsTrustedBackendHost(Uri? uri)
    {
        if (uri is null || !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;
        return uri.Host.Equals("k2p.pro", StringComparison.OrdinalIgnoreCase) ||
               uri.Host.EndsWith(".k2p.pro", StringComparison.OrdinalIgnoreCase);
    }

    private HttpRequestMessage CreateApiRequest(HttpMethod method, string relativeUrl, string? jsonBody = null)
    {
        var fullUri = new Uri(ApiHttp.BaseAddress!, relativeUrl);
        var req = new HttpRequestMessage(method, fullUri);

        // Attach Authorization and device headers ONLY to *.k2p.pro over HTTPS
        if (IsTrustedBackendHost(fullUri))
        {
            req.Headers.Add("X-Device-HWID", _storage.HardwareId);
            req.Headers.Add("X-Device-Name", _storage.DeviceName);

            var token = _storage.GetToken();
            if (!string.IsNullOrWhiteSpace(token))
            {
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            }
        }

        if (jsonBody is not null)
        {
            req.Content = new StringContent(jsonBody, Encoding.UTF8, "application/json");
        }

        return req;
    }

    private async Task<(bool Ok, T? Data, string? Error)> SendAsync<T>(
        HttpMethod method,
        string relativeUrl,
        object? body = null,
        CancellationToken ct = default)
    {
        var jsonBody = body is not null ? JsonSerializer.Serialize(body, JsonOptions) : null;
        try
        {
            using var req = CreateApiRequest(method, relativeUrl, jsonBody);
            using var resp = await ApiHttp.SendAsync(req, ct);
            var raw = await resp.Content.ReadAsStringAsync(ct);

            if (resp.StatusCode == HttpStatusCode.Unauthorized && IsTrustedBackendHost(req.RequestUri))
            {
                if (raw.Contains("DEVICE_REVOKED", StringComparison.OrdinalIgnoreCase))
                {
                    _storage.ClearAuth();
                    SessionRevoked?.Invoke("Это устройство было отвязано от аккаунта.");
                    return (false, default, "Устройство отвязано от аккаунта");
                }
                if (raw.Contains("INVALID_TOKEN", StringComparison.OrdinalIgnoreCase))
                {
                    _storage.ClearAuth();
                    SessionRevoked?.Invoke("Сессия истекла. Выполните вход повторно.");
                    return (false, default, "Сессия истекла");
                }
            }

            if (!resp.IsSuccessStatusCode)
            {
                var errModel = TryDeserialize<AuthResponse>(raw);
                var msg = errModel?.Message ?? errModel?.Error ?? $"Ошибка сервера ({(int)resp.StatusCode})";
                return (false, TryDeserialize<T>(raw), msg);
            }

            var data = TryDeserialize<T>(raw);
            return (true, data, null);
        }
        catch (Exception ex)
        {
            return (false, default, $"Ошибка сети: {FormatExceptionChain(ex)}");
        }
    }

    public static string FormatExceptionChain(Exception ex)
    {
        var messages = new List<string>();
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (!string.IsNullOrWhiteSpace(cur.Message) &&
                (messages.Count == 0 || !string.Equals(messages[^1], cur.Message, StringComparison.Ordinal)))
            {
                messages.Add(cur.Message);
            }
        }
        return messages.Count > 0 ? string.Join(" -> ", messages) : ex.GetType().Name;
    }

    public Task<(bool Ok, AuthResponse? Data, string? Error)> LoginAsync(string email, string password, CancellationToken ct = default)
    {
        return SendAsync<AuthResponse>(HttpMethod.Post, "api/auth/login", new LoginRequest(email, password), ct);
    }

    public Task<(bool Ok, EmailRegisterInitResponse? Data, string? Error)> RegisterEmailInitAsync(string email, string password, CancellationToken ct = default)
    {
        return SendAsync<EmailRegisterInitResponse>(HttpMethod.Post, "api/auth/register/email/init", new EmailRegisterInitRequest(email, password), ct);
    }

    public Task<(bool Ok, AuthResponse? Data, string? Error)> RegisterEmailVerifyAsync(string verifyToken, string code, CancellationToken ct = default)
    {
        return SendAsync<AuthResponse>(HttpMethod.Post, "api/auth/register/email/verify", new EmailRegisterVerifyRequest(verifyToken, code), ct);
    }

    public Task<(bool Ok, TgInitResponse? Data, string? Error)> InitTelegramAuthAsync(CancellationToken ct = default)
    {
        return SendAsync<TgInitResponse>(HttpMethod.Post, "api/auth/tg/init", ct: ct);
    }

    public Task<(bool Ok, TgCheckResponse? Data, string? Error)> CheckTelegramAuthAsync(string token, CancellationToken ct = default)
    {
        var url = $"api/auth/tg/check?token={Uri.EscapeDataString(token)}";
        return SendAsync<TgCheckResponse>(HttpMethod.Get, url, ct: ct);
    }

    public async Task LogoutAsync()
    {
        try
        {
            using var req = CreateApiRequest(HttpMethod.Post, "api/auth/logout");
            using var _ = await ApiHttp.SendAsync(req);
        }
        catch
        {
            // Ignore network failures on logout
        }
        finally
        {
            _storage.ClearAuth();
        }
    }

    public Task<(bool Ok, UserProfileResponse? Data, string? Error)> GetProfileAsync(CancellationToken ct = default)
    {
        return SendAsync<UserProfileResponse>(HttpMethod.Get, "api/client/profile", ct: ct);
    }

    public Task<(bool Ok, DevicesListResponse? Data, string? Error)> GetDevicesAsync(CancellationToken ct = default)
    {
        return SendAsync<DevicesListResponse>(HttpMethod.Get, "api/client/devices", ct: ct);
    }

    public Task<(bool Ok, AuthResponse? Data, string? Error)> DeleteDeviceAsync(string hwid, CancellationToken ct = default)
    {
        return SendAsync<AuthResponse>(HttpMethod.Delete, $"api/client/devices/{Uri.EscapeDataString(hwid)}", ct: ct);
    }

    public Task<(bool Ok, PriceListResponse? Data, string? Error)> GetPricesAsync(CancellationToken ct = default)
    {
        return SendAsync<PriceListResponse>(HttpMethod.Get, "api/payments/prices", ct: ct);
    }

    public Task<(bool Ok, CreatePaymentResponse? Data, string? Error)> CreatePaymentAsync(int months, CancellationToken ct = default)
    {
        return SendAsync<CreatePaymentResponse>(HttpMethod.Post, "api/payments/create", new CreatePaymentRequest(months, "windows"), ct);
    }

    public async Task<(string Body, string TrafficInfo)?> FetchSubscriptionAsync(string subUrl, CancellationToken ct = default)
    {
        try
        {
            using var resp = await PublicHttp.GetAsync(subUrl, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var body = await resp.Content.ReadAsStringAsync(ct);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var h in resp.Headers)
            {
                headers[h.Key] = string.Join(";", h.Value);
            }
            var traffic = SubscriptionParser.ParseTrafficInfo(headers);
            return (body, traffic);
        }
        catch
        {
            return null;
        }
    }

    public async Task<GithubReleaseModel?> GetLatestGithubReleaseAsync(CancellationToken ct = default)
    {
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, AppConfig.GithubReleasesApi);
            req.Headers.Accept.ParseAdd("application/vnd.github+json");
            using var resp = await PublicHttp.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode) return null;

            var releases = await resp.Content.ReadFromJsonAsync<List<GithubReleaseModel>>(JsonOptions, ct);
            return releases?.FirstOrDefault();
        }
        catch
        {
            return null;
        }
    }

    public async Task<bool> DownloadFileAsync(string url, string destinationPath, CancellationToken ct = default)
    {
        try
        {
            using var resp = await PublicHttp.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!resp.IsSuccessStatusCode) return false;

            var dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            var tempPath = destinationPath + ".tmp";
            await using (var fs = File.Create(tempPath))
            {
                await resp.Content.CopyToAsync(fs, ct);
            }

            File.Move(tempPath, destinationPath, overwrite: true);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static T? TryDeserialize<T>(string raw)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(raw, JsonOptions);
        }
        catch
        {
            return default;
        }
    }
}
