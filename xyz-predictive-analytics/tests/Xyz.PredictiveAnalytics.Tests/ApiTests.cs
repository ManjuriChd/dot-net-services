using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using Microsoft.IdentityModel.JsonWebTokens;
using Xyz.PredictiveAnalytics.Api.Auth;

namespace Xyz.PredictiveAnalytics.Tests;

public sealed class ApiTests : IDisposable
{
    private const string CookieName = "xyz_refresh";

    // A fresh app per test keeps the per-IP login rate limit and the fake sessions independent.
    private readonly ApiFactory _factory = new();
    private readonly HttpClient _client;

    public ApiTests() => _client = _factory.CreateApiClient();

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    private sealed record Session(SessionResponse Body, string RefreshCookie);

    private async Task<Session> LoginAsync(string email, string password)
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return new Session((await response.Content.ReadFromJsonAsync<SessionResponse>())!, RefreshCookieFrom(response));
    }

    private static string RefreshCookieFrom(HttpResponseMessage response)
    {
        var header = response.Headers.GetValues("Set-Cookie").Single(h => h.StartsWith(CookieName + "="));
        return header.Split(';')[0][(CookieName.Length + 1)..];
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? accessToken = null,
        string? refreshCookie = null, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(method, url) { Content = content };
        if (accessToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        }

        if (refreshCookie is not null)
        {
            request.Headers.Add("Cookie", $"{CookieName}={refreshCookie}");
        }

        return _client.SendAsync(request);
    }

    private static MultipartFormDataContent UploadOf(string fileName, string text, string contentType = "text/csv")
    {
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(text));
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return new MultipartFormDataContent { { file, "file", fileName } };
    }

    private const string SampleCsv = "plant_code,asset_code,sensor_tag,timestamp_utc,value\nP,A,S,2026-12-14T00:00:00Z,1\n";

    [Fact]
    public async Task Login_issues_thirty_minute_token_and_http_only_refresh_cookie()
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("ADMIN@xyz.local", "Admin@123"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = (await response.Content.ReadFromJsonAsync<SessionResponse>())!;
        Assert.Equal(1800, body.ExpiresInSeconds);
        Assert.Equal(Roles.Admin, body.User.Role);

        var cookie = response.Headers.GetValues("Set-Cookie").Single(h => h.StartsWith(CookieName + "="));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/api/auth", cookie, StringComparison.OrdinalIgnoreCase);

        var me = await SendAsync(HttpMethod.Get, "/api/auth/me", body.AccessToken);
        Assert.Equal(HttpStatusCode.OK, me.StatusCode);
    }

    [Fact]
    public async Task Wrong_password_is_rejected()
    {
        var response = await _client.PostAsJsonAsync("/api/auth/login", new LoginRequest("admin@xyz.local", "wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Refresh_issues_new_token_and_rotates_cookie()
    {
        var session = await LoginAsync("user@xyz.local", "User@123");

        var refreshed = await SendAsync(HttpMethod.Post, "/api/auth/refresh", refreshCookie: session.RefreshCookie);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        var body = (await refreshed.Content.ReadFromJsonAsync<SessionResponse>())!;
        Assert.NotEqual(new JsonWebToken(session.Body.AccessToken).Id, new JsonWebToken(body.AccessToken).Id);
        Assert.Equal(1800, body.ExpiresInSeconds);

        var reused = await SendAsync(HttpMethod.Post, "/api/auth/refresh", refreshCookie: session.RefreshCookie);
        Assert.Equal(HttpStatusCode.Unauthorized, reused.StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_tokens_and_relogin_issues_a_new_jwt()
    {
        var session = await LoginAsync("manager@xyz.local", "Manager@123");

        var logout = await SendAsync(HttpMethod.Post, "/api/auth/logout", session.Body.AccessToken, session.RefreshCookie);
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);

        var oldAccess = await SendAsync(HttpMethod.Get, "/api/auth/me", session.Body.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, oldAccess.StatusCode);

        var oldRefresh = await SendAsync(HttpMethod.Post, "/api/auth/refresh", refreshCookie: session.RefreshCookie);
        Assert.Equal(HttpStatusCode.Unauthorized, oldRefresh.StatusCode);

        var again = await LoginAsync("manager@xyz.local", "Manager@123");
        Assert.NotEqual(new JsonWebToken(session.Body.AccessToken).Id, new JsonWebToken(again.Body.AccessToken).Id);
        Assert.Equal(HttpStatusCode.OK, (await SendAsync(HttpMethod.Get, "/api/auth/me", again.Body.AccessToken)).StatusCode);
    }

    [Fact]
    public async Task Managers_cannot_upload()
    {
        var session = await LoginAsync("manager@xyz.local", "Manager@123");

        var response = await SendAsync(HttpMethod.Post, "/api/data/upload", session.Body.AccessToken,
            content: UploadOf("readings.csv", SampleCsv));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var telemetry = UploadOf("telemetry.csv", "time,tag_name,value,quality_code\n2026-12-14T00:00:00Z,BEARING_TEMP,61.5,good\n");
        telemetry.Add(new StringContent("telemetry"), "importType");
        var blueprint = await SendAsync(HttpMethod.Post, "/api/imports/csv", session.Body.AccessToken, content: telemetry);
        Assert.Equal(HttpStatusCode.Forbidden, blueprint.StatusCode);
        Assert.Empty(_factory.Imports.Jobs);
    }

    [Fact]
    public async Task Users_can_upload_telemetry_but_not_assets()
    {
        var session = await LoginAsync("user@xyz.local", "User@123");
        var telemetry = UploadOf("telemetry.csv", "time,tag_name,value,quality_code\n2026-12-14T00:00:00Z,BEARING_TEMP,61.5,good\n");
        telemetry.Add(new StringContent("telemetry"), "importType");

        var accepted = await SendAsync(HttpMethod.Post, "/api/imports/csv", session.Body.AccessToken, content: telemetry);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);

        var assets = UploadOf("assets.csv", "site_id,asset_code,name,asset_type\nPLANT-NORTH,PUMP-1,Pump,Pump\n");
        assets.Add(new StringContent("assets"), "importType");
        var forbidden = await SendAsync(HttpMethod.Post, "/api/imports/csv", session.Body.AccessToken, content: assets);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Upload_requires_sign_in()
    {
        var response = await SendAsync(HttpMethod.Post, "/api/data/upload", content: UploadOf("readings.csv", SampleCsv));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Admin_csv_upload_is_accepted_and_queued()
    {
        var session = await LoginAsync("admin@xyz.local", "Admin@123");

        var response = await SendAsync(HttpMethod.Post, "/api/data/upload", session.Body.AccessToken,
            content: UploadOf("readings.csv", SampleCsv, "text/csv"));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var job = Assert.Single(_factory.Imports.Jobs);
        Assert.Equal("queued", job.Status);
        Assert.Equal($"/api/data/uploads/{job.Id}", response.Headers.Location?.OriginalString);
    }

    [Theory]
    [InlineData("readings.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet")]
    [InlineData("readings.dwd", "application/octet-stream")]
    public async Task Admin_upload_rejects_other_file_types(string fileName, string contentType)
    {
        var session = await LoginAsync("admin@xyz.local", "Admin@123");

        var response = await SendAsync(HttpMethod.Post, "/api/data/upload", session.Body.AccessToken,
            content: UploadOf(fileName, SampleCsv, contentType));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Empty(_factory.Imports.Jobs);
    }

    [Fact]
    public async Task Admin_dashboard_is_admin_only()
    {
        var manager = await LoginAsync("manager@xyz.local", "Manager@123");
        var response = await SendAsync(HttpMethod.Get, "/api/dashboard/admin-summary", manager.Body.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);

        var history = await SendAsync(HttpMethod.Get, "/api/data/uploads", manager.Body.AccessToken);
        Assert.Equal(HttpStatusCode.OK, history.StatusCode);

        var overview = await SendAsync(HttpMethod.Get, "/api/dashboard/overview", manager.Body.AccessToken);
        Assert.NotEqual(HttpStatusCode.Forbidden, overview.StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, overview.StatusCode);
    }

    [Fact]
    public async Task User_cannot_open_manager_overview()
    {
        var user = await LoginAsync("user@xyz.local", "User@123");
        var response = await SendAsync(HttpMethod.Get, "/api/dashboard/overview", user.Body.AccessToken);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Stale_permission_version_returns_conflict()
    {
        var admin = await LoginAsync("admin@xyz.local", "Admin@123");
        var id = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var response = await SendAsync(HttpMethod.Put, $"/api/permissions/{id}", admin.Body.AccessToken,
            content: JsonContent.Create(new UpdatePermissionRequest(true, false, 99)));
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }

    [Fact]
    public async Task Force_logout_ends_the_target_session()
    {
        var admin = await LoginAsync("admin@xyz.local", "Admin@123");
        var user = await LoginAsync("user@xyz.local", "User@123");

        var forced = await SendAsync(
            HttpMethod.Post,
            $"/api/auth/users/{FakeAuthRepository.User.Id}/force-logout",
            admin.Body.AccessToken);
        Assert.Equal(HttpStatusCode.NoContent, forced.StatusCode);

        var me = await SendAsync(HttpMethod.Get, "/api/auth/me", user.Body.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, me.StatusCode);
    }
}
