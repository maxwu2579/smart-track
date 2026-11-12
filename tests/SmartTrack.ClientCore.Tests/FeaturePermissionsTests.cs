using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SmartTrack.ClientCore.Api;

namespace SmartTrack.ClientCore.Tests;

public class FeaturePermissionsTests
{
    private static CurrentUser User(UserRole role, params string[] features) =>
        new(Guid.NewGuid(), "synthetic", "Synthetic", role, Guid.NewGuid(), features);

    [Fact]
    public void Features_drive_pages_and_empty_operator_settings_are_hidden()
    {
        var admin = User(UserRole.FactoryAdmin);
        Assert.False(Permissions.CanOpenPage(admin, "profiles"));
        Assert.True(Permissions.CanOpenPage(admin, "permissions"));
        Assert.True(Permissions.CanOpenPage(admin, "settings"));
        var op = User(UserRole.Operator);
        Assert.False(Permissions.CanOpenPage(op, "settings"));
        Assert.True(Permissions.CanOpenPage(op, "console"));
        Assert.True(Permissions.CanOpenPage(op, "history"));
        Assert.True(Permissions.CanOpenPage(User(UserRole.Operator, "profiles"), "profiles"));
        Assert.True(Permissions.CanOpenPage(User(UserRole.Operator, "fixed_fields"), "settings"));
        Assert.False(Permissions.CanOpenPage(User(UserRole.Operator, "diagnostics"), "bench"));
        Assert.True(Permissions.CanOpenPage(User(UserRole.FactoryAdmin, "diagnostics"), "bench"));
    }

    [Theory]
    [InlineData("console", true)]
    [InlineData("settings", true)]
    [InlineData("diagnostics", true)]
    [InlineData("camera", false)]
    [InlineData("system", false)]
    [InlineData("bench", false)]
    [InlineData("history", false)]
    [InlineData("permissions", false)]
    public void Without_a_business_api_only_console_and_diagnostics_open(string page, bool open)
    {
        Assert.Equal(open, Permissions.CanOpenPageWithoutBusinessApi(page));
    }

    [Theory]
    [InlineData("camera")]
    [InlineData("plc")]
    [InlineData("accounts")]
    [InlineData("audit")]
    [InlineData("license")]
    public void Dangerous_features_never_reach_operator_even_with_invalid_server_data(string feature)
    {
        Assert.False(Permissions.Has(User(UserRole.Operator, feature), feature));
        Assert.False(Permissions.CanGrantOperator(User(UserRole.Super), feature, [feature]));
        Assert.True(Permissions.Has(User(UserRole.Super), feature));
    }

    [Fact]
    public void Matrix_only_enables_grantable_cells()
    {
        var super = User(UserRole.Super);
        var admin = User(UserRole.FactoryAdmin, "profiles");
        Assert.True(Permissions.CanEditRole(super, UserRole.FactoryAdmin));
        Assert.False(Permissions.CanEditRole(admin, UserRole.FactoryAdmin));
        Assert.True(Permissions.CanEditRole(admin, UserRole.Operator));
        Assert.False(Permissions.CanEditRole(User(UserRole.Operator), UserRole.Operator));
        Assert.True(Permissions.CanGrantOperator(admin, "profiles", ["profiles"]));
        Assert.False(Permissions.CanGrantOperator(admin, "profiles", []));
        Assert.False(Permissions.CanGrantOperator(admin, "unknown", ["unknown"]));
    }

    [Fact]
    public async Task Failed_menu_refresh_keeps_session_and_previous_features()
    {
        var session = new UserSession();
        var previous = User(UserRole.FactoryAdmin, "profiles");
        session.Start(new string('A', 43), previous);
        using var http = new HttpClient(new UserSessionHandler(session) { InnerHandler = new Failure() })
            { BaseAddress = new Uri("http://127.0.0.1/") };
        var api = new AccountsApiClient(http, session, new BackendLink(TimeProvider.System), NullLogger<AccountsApiClient>.Instance);
        Assert.False(await api.RefreshAsync(CancellationToken.None));
        Assert.Same(previous, session.User);
        Assert.True(session.IsLoggedIn);
    }

    private sealed class Failure : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized) { Content = JsonContent.Create(new { error_code = "session_required" }) });
    }
}
