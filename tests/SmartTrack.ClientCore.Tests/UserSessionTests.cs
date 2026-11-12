using System.Net;
using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using SmartTrack.ClientCore.Api;
using SmartTrack.ClientCore.Logging;

namespace SmartTrack.ClientCore.Tests;

public class UserSessionTests
{
    private static readonly CurrentUser User = new(Guid.NewGuid(), "alice", "Alice", UserRole.Operator, Guid.NewGuid(), []);
    private const string Token = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string NewToken = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => send(request, token);
    }

    private static HttpClient Client(UserSession session, Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) =>
        new(new UserSessionHandler(session) { InnerHandler = new Stub(send) }) { BaseAddress = new Uri("http://127.0.0.1/") };

    private static HttpResponseMessage Response(HttpStatusCode status, string body) => new(status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    [Fact]
    public async Task Header_is_added_only_when_signed_in()
    {
        var session = new UserSession();
        var observed = new List<string?>();
        using var client = Client(session, (request, _) =>
        {
            observed.Add(request.Headers.TryGetValues(UserSessionHandler.HeaderName, out var values) ? values.Single() : null);
            return Task.FromResult(Response(HttpStatusCode.OK, "{}"));
        });
        await client.GetAsync("first");
        session.Start(Token, User);
        await client.GetAsync("second");
        Assert.Equal(new string?[] { null, Token }, observed);
    }

    [Fact]
    public async Task Only_session_required_401_expires_and_body_remains_readable()
    {
        var session = new UserSession();
        session.Start(Token, User);
        var responses = new Queue<HttpResponseMessage>([
            Response(HttpStatusCode.Unauthorized, "{\"error_code\":\"station_authentication_required\"}"),
            Response(HttpStatusCode.Forbidden, "{\"error_code\":\"wrong_password\"}"),
            Response(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_required\"}"),
        ]);
        using var client = Client(session, (_, _) => Task.FromResult(responses.Dequeue()));
        await client.GetAsync("first");
        Assert.True(session.IsLoggedIn);
        await client.GetAsync("second");
        Assert.True(session.IsLoggedIn);
        using var last = await client.GetAsync("third");
        Assert.Contains("session_required", await last.Content.ReadAsStringAsync());
        Assert.False(session.IsLoggedIn);
        Assert.Equal(SignedOutReason.Expired, session.LastSignOut);
    }

    [Fact]
    public async Task Late_refusal_cannot_expire_new_session()
    {
        var session = new UserSession();
        session.Start(Token, User);
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var client = Client(session, async (_, _) =>
        {
            arrived.SetResult();
            await release.Task;
            return Response(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_required\"}");
        });
        var pending = client.GetAsync("slow");
        await arrived.Task;
        var newer = User with { Username = "bob" };
        session.Start(NewToken, newer);
        release.SetResult();
        using var result = await pending;
        Assert.Equal(newer, session.User);
        Assert.Equal(SignedOutReason.None, session.LastSignOut);
    }

    [Fact]
    public async Task Login_sets_user_and_locked_result_reports_minutes()
    {
        var session = new UserSession();
        var id = Guid.NewGuid();
        var factory = Guid.NewGuid();
        var replies = new Queue<HttpResponseMessage>([
            Response(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new
            {
                session_token = Token,
                user = new { id, username = "alice", display_name = "Alice", role = "OPERATOR", factory_id = factory, features = new[] { "history_export" } },
            })),
            Response((HttpStatusCode)423, "{\"error_code\":\"account_locked\"}"),
        ]);
        replies.Last().Headers.TryAddWithoutValidation("Retry-After", "240");
        using var http = Client(session, (_, _) => Task.FromResult(replies.Dequeue()));
        var api = new AccountsApiClient(http, session, new BackendLink(TimeProvider.System), NullLogger<AccountsApiClient>.Instance);
        var login = await api.LoginAsync("alice", "password", CancellationToken.None);
        Assert.True(login.Ok);
        Assert.Equal(id, session.User!.Id);
        Assert.Equal(new[] { "history_export" }, session.User.Features);
        var locked = await api.LoginAsync("alice", "wrong", CancellationToken.None);
        Assert.False(locked.Ok);
        Assert.Equal(240, locked.RetryAfterSeconds);
        Assert.Contains("4 minutes", locked.Message);
        Assert.True(session.IsLoggedIn);
    }

    [Fact]
    public async Task Unknown_roles_are_rejected_without_replacing_a_session()
    {
        var session = new UserSession();
        session.Start(Token, User);
        using var http = Client(session, (_, _) => Task.FromResult(Response(HttpStatusCode.OK,
            System.Text.Json.JsonSerializer.Serialize(new
            {
                session_token = NewToken,
                user = new { id = Guid.NewGuid(), username = "bob", display_name = "Bob", role = "UNKNOWN", factory_id = (Guid?)null, features = Array.Empty<string>() },
            }))));
        var api = new AccountsApiClient(http, session, new BackendLink(TimeProvider.System), NullLogger<AccountsApiClient>.Instance);
        Assert.False((await api.LoginAsync("bob", "password", CancellationToken.None)).Ok);
        Assert.Equal(User, session.User);
    }

    [Fact]
    public async Task Switching_and_signing_out_clear_locally_without_waiting_for_remote_logout()
    {
        var session = new UserSession();
        session.Start(Token, User);
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var http = Client(session, async (request, _) =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/login", StringComparison.Ordinal))
            {
                return Response(HttpStatusCode.OK, System.Text.Json.JsonSerializer.Serialize(new
                {
                    session_token = NewToken,
                    user = new { id = Guid.NewGuid(), username = "bob", display_name = "Bob", role = "OPERATOR", factory_id = (Guid?)null, features = Array.Empty<string>() },
                }));
            }
            if (request.Headers.GetValues(UserSessionHandler.HeaderName).Single() == Token)
            {
                received.TrySetResult();
                await release.Task;
                return Response(HttpStatusCode.Unauthorized, "{\"error_code\":\"session_required\"}");
            }
            return Response(HttpStatusCode.NoContent, "");
        });
        var api = new AccountsApiClient(http, session, new BackendLink(TimeProvider.System), NullLogger<AccountsApiClient>.Instance);
        Assert.True((await api.LoginAsync("bob", "password", CancellationToken.None)).Ok);
        await received.Task;
        Assert.Equal("bob", session.User!.Username);
        release.SetResult();
        await api.LogoutAsync(CancellationToken.None);
        Assert.False(session.IsLoggedIn);
        Assert.Equal(SignedOutReason.LoggedOut, session.LastSignOut);
    }

    [Theory]
    [InlineData(null, false, false, false)]
    [InlineData(UserRole.Super, true, true, true)]
    [InlineData(UserRole.FactoryAdmin, true, true, true)]
    [InlineData(UserRole.Operator, true, false, false)]
    public void Permissions_follow_role_table(UserRole? role, bool signedIn, bool admin, bool export)
    {
        var user = role is null ? null : User with { Role = role.Value, Features = admin ? Permissions.Features.Select(f => f.Key).ToArray() : [] };
        Assert.True(Permissions.CanOpenPage(user, "console"));
        Assert.Equal(signedIn, Permissions.CanOpenPage(user, "history"));
        foreach (var key in new[] { "profiles", "batches", "settings", "camera", "system", "fixed", "diagnostics", "export-templates", "bench" })
        {
            Assert.Equal(admin, Permissions.CanOpenPage(user, key));
        }
        Assert.False(Permissions.CanOpenPage(user, "unknown"));
        Assert.Equal(signedIn, Permissions.CanOperateConsole(user));
        Assert.Equal(admin, Permissions.CanManagePermissions(user));
        Assert.Equal(export, Permissions.CanExportHistory(user));
        if (role == UserRole.Operator)
        {
            Assert.True(Permissions.CanExportHistory(user! with { Features = ["history_export"] }));
        }
    }

    [Fact]
    public void Redactors_mask_session_and_password_fields()
    {
        var text = "X-SmartTrack-Session: HEADERSECRET\n{\"session_token\":\"TOKENSECRET\", \"new_password\":\"NEWSECRET\", \"current_password\":\"CURRENTSECRET\", \"password\":\"PASSWORDSECRET\"}";
        foreach (var result in new[] { LogRedactor.Redact(text, null), DiagnosticsRedactor.Redact(text) })
        {
            foreach (var secret in new[] { "HEADERSECRET", "TOKENSECRET", "NEWSECRET", "CURRENTSECRET", "PASSWORDSECRET" })
            {
                Assert.DoesNotContain(secret, result);
            }
        }
        Assert.True(DiagnosticsRedactor.Sensitive("X-SmartTrack-Session"));
    }
}
