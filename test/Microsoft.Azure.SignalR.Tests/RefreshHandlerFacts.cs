// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#if NET11_0_OR_GREATER
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

using Azure;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Azure.SignalR.Protocol;
using Microsoft.Azure.SignalR.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

using Moq;

using Xunit;

namespace Microsoft.Azure.SignalR.Tests;

public class RefreshHandlerFacts
{
    private const string ConnectionString = "Endpoint=http://localhost;Port=8080;AccessKey=ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ABCDEFGH;Version=1.0;";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProcessAsync_RuntimeSuccess_ForwardsRequestAndReturnsTokenWithRuntimeClaims(bool configureCallback)
    {
        const string connectionToken = "refresh-connection-token";
        var expiration = new DateTimeOffset(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var serviceEndpoint = new ServiceEndpoint(ConnectionString.Replace("localhost", "owning-endpoint", StringComparison.Ordinal));
        var owningEndpoint = new HubServiceEndpoint(
            nameof(TestHub), new ServiceEndpointProvider(serviceEndpoint, new ServiceOptions()), serviceEndpoint);
        var manager = new FakeServiceConnectionManager<TestHub>
        {
            ClaimsResult = new GetConnectionClaimsResult(
                AckStatus.Ok, new[] { new Claim("tenant", "previous-tenant") }, owningEndpoint),
            RefreshResult = new RefreshAuthResult(AckStatus.Ok, new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "alice"),
                new Claim("tenant", "runtime-tenant"),
            }, owningEndpoint),
        };
        AuthenticationRefreshContext captured = null;
        await using var fixture = await CreateFixtureAsync(
            callback: configureCallback ? refreshContext =>
            {
                captured = refreshContext;
                return Task.FromResult(true);
            } : null,
            manager);
        using var cancellation = new CancellationTokenSource();
        var context = fixture.CreateContext();
        context.Request.Headers["X-SignalR-Connection-Token"] = connectionToken;
        context.RequestAborted = cancellation.Token;
        context.Features.Set(Mock.Of<IAuthenticateResultFeature>(feature =>
            feature.AuthenticateResult == AuthenticateResult.Success(new AuthenticationTicket(
                context.User, new AuthenticationProperties { ExpiresUtc = expiration }, "TestAuth"))));

        await fixture.Handler.ProcessAsync(context);

        Assert.Equal(1, manager.RefreshCallCount);
        Assert.NotNull(manager.RefreshMessage);
        Assert.Equal(connectionToken, manager.RefreshMessage.ConnectionToken);
        Assert.Equal(expiration, manager.RefreshMessage.ExpireTime);
        Assert.Equal(cancellation.Token, manager.RefreshCancellationToken);
        Assert.NotNull(manager.RefreshMessage.Claims);
        Assert.Equal(4, manager.RefreshMessage.Claims.Length);
        Assert.Equal("alice", Assert.Single(manager.RefreshMessage.Claims, claim => claim.Type == ClaimTypes.NameIdentifier).Value);
        Assert.Equal("alice", Assert.Single(manager.RefreshMessage.Claims, claim => claim.Type == Constants.ClaimType.UserId).Value);
        Assert.Equal("TestAuth", Assert.Single(manager.RefreshMessage.Claims, claim => claim.Type == Constants.ClaimType.AuthenticationType).Value);
        Assert.Equal("fabrikam", Assert.Single(manager.RefreshMessage.Claims, claim => claim.Type == "tenant").Value);
        if (configureCallback)
        {
            Assert.Equal(1, manager.GetClaimsCallCount);
            Assert.NotNull(manager.GetClaimsMessage);
            Assert.Equal(connectionToken, manager.GetClaimsMessage.ConnectionToken);
            Assert.Equal(cancellation.Token, manager.GetClaimsCancellationToken);
            Assert.Same(owningEndpoint, manager.PreferredEndpoint);
            Assert.NotNull(captured);
            Assert.Same(context, captured.HttpContext);
            Assert.Same(context.User, captured.NewUser);
            Assert.Equal(expiration, captured.NewExpiration);
            Assert.Equal("previous-tenant", Assert.Single(captured.PreviousUser.FindAll("tenant")).Value);
        }
        else
        {
            Assert.Equal(0, manager.GetClaimsCallCount);
            Assert.Null(manager.GetClaimsMessage);
            Assert.Null(manager.PreferredEndpoint);
            Assert.Null(captured);
        }
        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal("application/json", context.Response.ContentType);
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        var accessToken = document.RootElement.GetProperty("accessToken").GetString();
        Assert.False(string.IsNullOrEmpty(accessToken));
        Assert.Equal((int)Constants.Periods.DefaultAccessTokenLifetime.TotalSeconds,
            document.RootElement.GetProperty("tokenLifetimeSeconds").GetInt32());
        var token = JwtTokenHelper.JwtHandler.ReadJwtToken(accessToken);
        Assert.Equal("runtime-tenant", Assert.Single(token.Claims, claim => claim.Type == "tenant").Value);
        Assert.Equal("alice", Assert.Single(token.Claims, claim => claim.Type == "nameid").Value);
        Assert.Equal("owning-endpoint", new Uri(Assert.Single(token.Audiences)).Host);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ProcessAsync_MissingOrEmptyConnectionTokenHeader_ReturnsBadRequestWithoutRefreshing(
        bool includeEmptyHeader, bool includeQueryToken)
    {
        var callbackCalled = false;
        var manager = new FakeServiceConnectionManager<TestHub>();
        await using var fixture = await CreateFixtureAsync(
            callback: _ =>
            {
                callbackCalled = true;
                return Task.FromResult(true);
            },
            manager);
        var context = fixture.CreateContext();
        context.Request.Headers.Remove("X-SignalR-Connection-Token");
        if (includeEmptyHeader)
        {
            context.Request.Headers["X-SignalR-Connection-Token"] = string.Empty;
        }
        if (includeQueryToken)
        {
            context.Request.QueryString = new QueryString("?id=query-connection-token");
        }

        await fixture.Handler.ProcessAsync(context);

        Assert.Equal(StatusCodes.Status400BadRequest, context.Response.StatusCode);
        Assert.Equal("missing_connection_token", await ReadErrorAsync(context));
        Assert.Equal(0, manager.GetClaimsCallCount);
        Assert.False(callbackCalled);
        Assert.Equal(0, manager.RefreshCallCount);
    }

    [Fact]
    public async Task ProcessAsync_ConflictingQueryToken_UsesHeaderForClaimsLookupAndRefresh()
    {
        var callbackCalled = false;
        var manager = new FakeServiceConnectionManager<TestHub>();
        await using var fixture = await CreateFixtureAsync(
            callback: _ =>
            {
                callbackCalled = true;
                return Task.FromResult(true);
            },
            manager);
        manager.RefreshResult = new RefreshAuthResult(
            AckStatus.Ok, new[] { new Claim("tenant", "runtime-tenant") }, fixture.Endpoint);
        var context = fixture.CreateContext();
        context.Request.Headers["X-SignalR-Connection-Token"] = "header-connection-token";
        context.Request.QueryString = new QueryString("?id=query-connection-token");

        await fixture.Handler.ProcessAsync(context);

        Assert.Equal(StatusCodes.Status200OK, context.Response.StatusCode);
        Assert.Equal(1, manager.GetClaimsCallCount);
        Assert.Equal("header-connection-token", manager.GetClaimsMessage.ConnectionToken);
        Assert.True(callbackCalled);
        Assert.Equal(1, manager.RefreshCallCount);
        Assert.Equal("header-connection-token", manager.RefreshMessage.ConnectionToken);
    }

    [Fact]
    public async Task ProcessAsync_CallbackReceivesFilteredPreviousUserAndNullExpiration()
    {
        AuthenticationRefreshContext captured = null;
        var manager = new FakeServiceConnectionManager<TestHub>
        {
            ClaimsResult = new GetConnectionClaimsResult(AckStatus.Ok, new[]
            {
                new Claim(Constants.ClaimType.AuthenticationType, "CustomAuth"),
                new Claim(Constants.ClaimType.AzureSignalRUserPrefix + "exp", "application-expiration"),
                new Claim("exp", "service-expiration"),
                new Claim("iat", "service-issued-at"),
                new Claim(Constants.ClaimType.AuthExpiresOn, "12345"),
                new Claim("tenant", "contoso"),
            }),
        };
        await using var fixture = await CreateFixtureAsync(
            callback: context =>
            {
                captured = context;
                return Task.FromResult(false);
            },
            manager);
        var context = fixture.CreateContext();

        await fixture.Handler.ProcessAsync(context);

        Assert.Equal(StatusCodes.Status403Forbidden, context.Response.StatusCode);
        Assert.NotNull(captured);
        Assert.Null(captured.NewExpiration);
        Assert.Equal("application-expiration", Assert.Single(captured.PreviousUser.FindAll("exp")).Value);
        Assert.Equal("contoso", captured.PreviousUser.FindFirst("tenant")?.Value);
        Assert.DoesNotContain(captured.PreviousUser.Claims, claim => claim.Type is "iat" || claim.Type.StartsWith(Constants.ClaimType.AzureSignalRSysPrefix, StringComparison.Ordinal));
        Assert.Equal(1, manager.GetClaimsCallCount);
        Assert.Equal(0, manager.RefreshCallCount);
    }

    [Fact]
    public async Task ProcessAsync_CallbackThrows_ReturnsControlledInternalErrorWithoutRefreshing()
    {
        var manager = new FakeServiceConnectionManager<TestHub>
        {
            ClaimsResult = new GetConnectionClaimsResult(AckStatus.Ok, Array.Empty<Claim>()),
        };
        await using var fixture = await CreateFixtureAsync(
            callback: _ => throw new InvalidOperationException("Test callback failure."),
            manager);
        var context = fixture.CreateContext();

        await fixture.Handler.ProcessAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("internal_server_error", await ReadErrorAsync(context));
        Assert.Equal(1, manager.GetClaimsCallCount);
        Assert.Equal(0, manager.RefreshCallCount);
    }

    [Theory]
    [InlineData((int)AckStatus.NotFound, StatusCodes.Status404NotFound, "connection_not_found")]
    [InlineData((int)AckStatus.InternalServerError, StatusCodes.Status500InternalServerError, "internal_server_error")]
    public async Task ProcessAsync_ClaimsLookupFailure_ReturnsMappedErrorWithoutRefreshing(int status, int expectedStatusCode, string expectedError)
    {
        var manager = new FakeServiceConnectionManager<TestHub>
        {
            ClaimsResult = new GetConnectionClaimsResult((AckStatus)status),
        };
        await using var fixture = await CreateFixtureAsync(
            callback: _ => Task.FromResult(true),
            manager);
        var context = fixture.CreateContext();

        await fixture.Handler.ProcessAsync(context);

        Assert.Equal(expectedStatusCode, context.Response.StatusCode);
        Assert.Equal(expectedError, await ReadErrorAsync(context));
        Assert.Equal(1, manager.GetClaimsCallCount);
        Assert.Equal(0, manager.RefreshCallCount);
    }

    [Theory]
    [InlineData((int)AckStatus.NotFound, StatusCodes.Status404NotFound, "connection_not_found")]
    [InlineData((int)AckStatus.Forbidden, StatusCodes.Status403Forbidden, "permission_change_rejected")]
    [InlineData((int)AckStatus.InternalServerError, StatusCodes.Status500InternalServerError, "internal_server_error")]
    public async Task ProcessAsync_RuntimeFailure_ReturnsMappedError(int status, int expectedStatusCode, string expectedError)
    {
        var manager = new FakeServiceConnectionManager<TestHub>
        {
            RefreshResult = new RefreshAuthResult((AckStatus)status),
        };
        await using var fixture = await CreateFixtureAsync(manager: manager);
        var context = fixture.CreateContext();

        await fixture.Handler.ProcessAsync(context);

        Assert.Equal(expectedStatusCode, context.Response.StatusCode);
        Assert.Equal(expectedError, await ReadErrorAsync(context));
        Assert.Equal(1, manager.RefreshCallCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ProcessAsync_IncompleteSuccessPayload_ReturnsInternalError(int payloadMode)
    {
        var manager = new FakeServiceConnectionManager<TestHub>();
        await using var fixture = await CreateFixtureAsync(manager: manager);
        manager.RefreshResult = payloadMode switch
        {
            0 => new RefreshAuthResult(AckStatus.Ok, claims: null, fixture.Endpoint),
            1 => new RefreshAuthResult(AckStatus.Ok, Array.Empty<Claim>(), fixture.Endpoint),
            _ => new RefreshAuthResult(AckStatus.Ok, new[] { new Claim("tenant", "contoso") }, owningEndpoint: null),
        };
        var context = fixture.CreateContext();

        await fixture.Handler.ProcessAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("internal_server_error", await ReadErrorAsync(context));
    }

    [Fact]
    public async Task ProcessAsync_TokenGenerationThrows_ReturnsInternalError()
    {
        var manager = new FakeServiceConnectionManager<TestHub>();
        var provider = new Mock<IServiceEndpointProvider>();
        provider
            .Setup(instance => instance.GenerateClientAccessTokenAsync(
                It.IsAny<string>(),
                It.IsAny<IEnumerable<Claim>>(),
                It.IsAny<TimeSpan?>()))
            .ThrowsAsync(new InvalidOperationException("Test token generation failure."));
        var serviceEndpoint = new ServiceEndpoint(ConnectionString);
        var failingEndpoint = new HubServiceEndpoint(nameof(TestHub), provider.Object, serviceEndpoint);
        var endpointManager = new Mock<IServiceEndpointManager>();
        endpointManager.SetupGet(instance => instance.Endpoints).Returns(
            new Dictionary<ServiceEndpoint, ServiceEndpoint> { [serviceEndpoint] = serviceEndpoint });
        endpointManager.Setup(instance => instance.GetEndpoints(nameof(TestHub))).Returns(new[] { failingEndpoint });
        endpointManager.Setup(instance => instance.GetEndpointProvider(serviceEndpoint)).Returns(provider.Object);
        await using var fixture = await CreateFixtureAsync(
            manager: manager,
            endpointManager: endpointManager.Object);
        manager.RefreshResult = new RefreshAuthResult(
            AckStatus.Ok,
            new[] { new Claim("tenant", "contoso") },
            failingEndpoint);
        var context = fixture.CreateContext();

        await fixture.Handler.ProcessAsync(context);

        Assert.Equal(StatusCodes.Status500InternalServerError, context.Response.StatusCode);
        Assert.Equal("internal_server_error", await ReadErrorAsync(context));
        Assert.Equal(1, manager.RefreshCallCount);
        provider.Verify(instance => instance.GenerateClientAccessTokenAsync(
            nameof(TestHub),
            It.Is<IEnumerable<Claim>>(claims =>
                claims.Count() == 1
                && claims.Single().Type == "tenant"
                && claims.Single().Value == "contoso"),
            Constants.Periods.DefaultAccessTokenLifetime), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ProcessAsync_MultipleRoutesForSameHub_UsesMatchedEndpointOptions(bool mapDisabledRouteFirst)
    {
        var shortMaxExpiration = TimeSpan.FromMinutes(5);
        var longMaxExpiration = TimeSpan.FromMinutes(15);
        var ticketLifetime = TimeSpan.FromMinutes(30);
        var allowCallbackCount = 0;
        var rejectCallbackCount = 0;
        DateTimeOffset? capturedAllowExpiration = null;
        DateTimeOffset? capturedRejectExpiration = null;

        var manager = new FakeServiceConnectionManager<TestHub>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services
            .AddAuthentication(MultiRouteRefreshAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, MultiRouteRefreshAuthHandler>(MultiRouteRefreshAuthHandler.SchemeName, static _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSignalR().AddAzureSignalR(options =>
        {
            options.ConnectionString = ConnectionString;
            options.AccessTokenLifetime = TimeSpan.FromDays(1);
        });
        builder.Services.AddSingleton<IServiceConnectionManager<TestHub>>(manager);
        builder.Services.AddSingleton<IServiceConnectionFactory>(new TestServiceConnectionFactory());

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();

        void MapDisabledRoute()
        {
            app.MapHub<TestHub>("/hub-disabled", options =>
            {
                options.EnableAuthenticationRefresh = false;
                options.OnAuthenticationRefresh = _ => throw new InvalidOperationException("Disabled route callback must not run.");
            });
        }

        void MapEnabledRoutes()
        {
            app.MapHub<TestHub>("/hub-allow", options =>
            {
                options.EnableAuthenticationRefresh = true;
                options.MaximumAuthenticationExpiration = shortMaxExpiration;
                options.CloseOnAuthenticationExpiration = true;
                options.OnAuthenticationRefresh = refreshContext =>
                {
                    allowCallbackCount++;
                    capturedAllowExpiration = refreshContext.NewExpiration;
                    return Task.FromResult(true);
                };
            });

            app.MapHub<TestHub>("/hub-reject", options =>
            {
                options.EnableAuthenticationRefresh = true;
                options.MaximumAuthenticationExpiration = longMaxExpiration;
                options.CloseOnAuthenticationExpiration = false;
                options.OnAuthenticationRefresh = refreshContext =>
                {
                    rejectCallbackCount++;
                    capturedRejectExpiration = refreshContext.NewExpiration;
                    return Task.FromResult(false);
                };
            });
        }

        if (mapDisabledRouteFirst)
        {
            MapDisabledRoute();
            MapEnabledRoutes();
        }
        else
        {
            MapEnabledRoutes();
            MapDisabledRoute();
        }

        await app.StartAsync();
        var endpoint = app.Services.GetRequiredService<IServiceEndpointManager>().GetEndpoints(nameof(TestHub)).Single();
        manager.ClaimsResult = new GetConnectionClaimsResult(AckStatus.Ok, new[] { new Claim("tenant", "previous-tenant") }, endpoint);
        manager.RefreshResult = new RefreshAuthResult(AckStatus.Ok, new[] { new Claim("tenant", "runtime-tenant") }, endpoint);

        using var client = app.GetTestClient();
        var ticketExpiresUtc = DateTimeOffset.UtcNow.Add(ticketLifetime);

        using (var disabledResponse = await SendRefreshRequestAsync(client, "/hub-disabled/refresh", ticketExpiresUtc))
        {
            Assert.Equal(HttpStatusCode.NotFound, disabledResponse.StatusCode);
            Assert.Equal(0, allowCallbackCount);
            Assert.Equal(0, rejectCallbackCount);
            Assert.Equal(0, manager.GetClaimsCallCount);
            Assert.Equal(0, manager.RefreshCallCount);
        }

        // Also verify RefreshHandler directly rejects an endpoint whose HttpConnectionDispatcherOptions has EnableAuthenticationRefresh = false,
        // even when another route for the same hub has EnableAuthenticationRefresh = true.
        var disabledEndpoint = app.Services
            .GetRequiredService<EndpointDataSource>()
            .Endpoints
            .First(e => e.DisplayName?.Contains("/hub-disabled", StringComparison.Ordinal) == true);
        var directDisabledContext = CreateContext(disabledEndpoint);
        await app.Services.GetRequiredService<RefreshHandler<TestHub>>().ProcessAsync(directDisabledContext);
        Assert.Equal(StatusCodes.Status404NotFound, directDisabledContext.Response.StatusCode);
        Assert.Equal("refresh_disabled", await ReadErrorAsync(directDisabledContext));

        // Also verify that an HttpContext with no matched Endpoint falls back to new HttpConnectionDispatcherOptions()
        // rather than borrowing options from another registered route.
        var unmatchedContext = CreateContext(endpoint: null);
        await app.Services.GetRequiredService<RefreshHandler<TestHub>>().ProcessAsync(unmatchedContext);
        Assert.Equal(StatusCodes.Status404NotFound, unmatchedContext.Response.StatusCode);
        Assert.Equal("refresh_disabled", await ReadErrorAsync(unmatchedContext));

        using (var rejectResponse = await SendRefreshRequestAsync(client, "/hub-reject/refresh", ticketExpiresUtc))
        {
            Assert.Equal(HttpStatusCode.Forbidden, rejectResponse.StatusCode);
            using var doc = JsonDocument.Parse(await rejectResponse.Content.ReadAsStringAsync());
            Assert.Equal("permission_change_rejected", doc.RootElement.GetProperty("error").GetString());
            Assert.Equal(0, allowCallbackCount);
            Assert.Equal(1, rejectCallbackCount);
            Assert.NotNull(capturedRejectExpiration);
            Assert.InRange(capturedRejectExpiration.Value - DateTimeOffset.UtcNow, longMaxExpiration - TimeSpan.FromSeconds(10), longMaxExpiration + TimeSpan.FromSeconds(2));
            Assert.Equal(1, manager.GetClaimsCallCount);
            Assert.Equal(0, manager.RefreshCallCount);
        }

        using (var allowResponse = await SendRefreshRequestAsync(client, "/hub-allow/refresh", ticketExpiresUtc))
        {
            Assert.Equal(HttpStatusCode.OK, allowResponse.StatusCode);
            Assert.Equal(1, allowCallbackCount);
            Assert.Equal(1, rejectCallbackCount);
            Assert.NotNull(capturedAllowExpiration);
            Assert.InRange(capturedAllowExpiration.Value - DateTimeOffset.UtcNow, shortMaxExpiration - TimeSpan.FromSeconds(10), shortMaxExpiration + TimeSpan.FromSeconds(2));
            Assert.Equal(2, manager.GetClaimsCallCount);
            Assert.Equal(1, manager.RefreshCallCount);
            Assert.InRange(manager.RefreshMessage.ExpireTime - DateTimeOffset.UtcNow, shortMaxExpiration - TimeSpan.FromSeconds(10), shortMaxExpiration + TimeSpan.FromSeconds(2));
            Assert.Contains(manager.RefreshMessage.Claims, c => c.Type == Constants.ClaimType.CloseOnAuthExpiration && c.Value == "true");
            var allowAuthExp = DateTimeOffset.FromUnixTimeSeconds(long.Parse(
                Assert.Single(manager.RefreshMessage.Claims, c => c.Type == Constants.ClaimType.AuthExpiresOn).Value,
                CultureInfo.InvariantCulture));
            Assert.InRange(allowAuthExp - DateTimeOffset.UtcNow, shortMaxExpiration - TimeSpan.FromSeconds(10), shortMaxExpiration + TimeSpan.FromSeconds(2));

            using var doc = JsonDocument.Parse(await allowResponse.Content.ReadAsStringAsync());
            var tokenLifetimeSeconds = doc.RootElement.GetProperty("tokenLifetimeSeconds").GetInt32();
            Assert.InRange(tokenLifetimeSeconds, (int)shortMaxExpiration.TotalSeconds - 10, (int)shortMaxExpiration.TotalSeconds);
        }
    }

    private static Task<HttpResponseMessage> SendRefreshRequestAsync(HttpClient client, string requestUri, DateTimeOffset expiresUtc)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Headers.Add("X-SignalR-Connection-Token", "connection-token");
        request.Headers.Add(MultiRouteRefreshAuthHandler.ExpiresHeaderName, expiresUtc.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        return client.SendAsync(request);
    }

    private sealed class MultiRouteRefreshAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "MultiRouteRefreshTestAuth";
        public const string ExpiresHeaderName = "X-Test-Expires";

        public MultiRouteRefreshAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(ExpiresHeaderName, out var rawExpires)
                || !long.TryParse(rawExpires.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var unixSeconds))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim("tenant", "fabrikam") },
                SchemeName);
            var properties = new AuthenticationProperties
            {
                ExpiresUtc = DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
            };
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), properties, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }

    private static async Task<Fixture> CreateFixtureAsync(
        Func<AuthenticationRefreshContext, Task<bool>> callback = null,
        FakeServiceConnectionManager<TestHub> manager = null,
        IServiceEndpointManager endpointManager = null)
    {
        manager ??= new FakeServiceConnectionManager<TestHub>();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR().AddAzureSignalR(options => options.ConnectionString = ConnectionString);
        builder.Services.AddSingleton<IServiceConnectionManager<TestHub>>(manager);
        builder.Services.AddSingleton<IServiceConnectionFactory>(new TestServiceConnectionFactory());
        if (endpointManager is not null)
        {
            builder.Services.AddSingleton(endpointManager);
        }
        var app = builder.Build();
        app.MapHub<TestHub>("/hub", options =>
        {
            options.EnableAuthenticationRefresh = true;
            options.OnAuthenticationRefresh = callback;
        });
        await app.StartAsync();
        var endpoint = app.Services.GetRequiredService<IServiceEndpointManager>().GetEndpoints(nameof(TestHub)).Single();
        var routeEndpoint = app.Services
            .GetRequiredService<EndpointDataSource>()
            .Endpoints
            .First(e => e.Metadata.GetMetadata<HubMetadata>()?.HubType == typeof(TestHub)
                && e.Metadata.GetMetadata<HttpConnectionDispatcherOptions>() != null);
        return new Fixture(app, app.Services.GetRequiredService<RefreshHandler<TestHub>>(), manager, endpoint, routeEndpoint);
    }

    private static DefaultHttpContext CreateContext(Endpoint endpoint = null)
    {
        var context = new DefaultHttpContext();
        if (endpoint is not null)
        {
            context.SetEndpoint(endpoint);
        }
        context.Request.Method = HttpMethods.Post;
        context.Request.Headers["X-SignalR-Connection-Token"] = "connection-token";
        context.Response.Body = new MemoryStream();
        context.User = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, "alice"), new Claim("tenant", "fabrikam") },
            "TestAuth"));
        return context;
    }

    private static async Task<string> ReadErrorAsync(HttpContext context)
    {
        context.Response.Body.Position = 0;
        using var document = await JsonDocument.ParseAsync(context.Response.Body);
        return document.RootElement.GetProperty("error").GetString();
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly WebApplication _app;
        private readonly Endpoint _routeEndpoint;

        public Fixture(
            WebApplication app,
            RefreshHandler<TestHub> handler,
            FakeServiceConnectionManager<TestHub> manager,
            HubServiceEndpoint endpoint,
            Endpoint routeEndpoint)
        {
            _app = app;
            Handler = handler;
            Manager = manager;
            Endpoint = endpoint;
            _routeEndpoint = routeEndpoint;
        }

        public RefreshHandler<TestHub> Handler { get; }

        public FakeServiceConnectionManager<TestHub> Manager { get; }

        public HubServiceEndpoint Endpoint { get; }

        public DefaultHttpContext CreateContext() => RefreshHandlerFacts.CreateContext(_routeEndpoint);

        public ValueTask DisposeAsync() => _app.DisposeAsync();
    }

    private sealed class TestHub : Hub
    {
    }

    private sealed class FakeServiceConnectionManager<THub> : IServiceConnectionManager<THub> where THub : Hub
    {
        public RefreshAuthResult RefreshResult { get; set; } = new(AckStatus.InternalServerError);

        public GetConnectionClaimsResult ClaimsResult { get; set; } = new(AckStatus.Ok, Array.Empty<Claim>());

        public int RefreshCallCount { get; private set; }

        public int GetClaimsCallCount { get; private set; }

        public RefreshAuthMessage RefreshMessage { get; private set; }

        public CancellationToken RefreshCancellationToken { get; private set; }

        public HubServiceEndpoint PreferredEndpoint { get; private set; }

        public GetConnectionClaimsMessage GetClaimsMessage { get; private set; }

        public CancellationToken GetClaimsCancellationToken { get; private set; }

        public void SetServiceConnection(IServiceConnectionContainer serviceConnection)
        {
        }

        public Task StartAsync() => Task.CompletedTask;

        public Task StopAsync() => Task.CompletedTask;

        public Task OfflineAsync(GracefulShutdownMode mode, CancellationToken token) => Task.CompletedTask;

        public Task CloseClientConnections(CancellationToken token) => Task.CompletedTask;

        public Task WriteAsync(ServiceMessage serviceMessage) => Task.CompletedTask;

        public Task<bool> WriteAckableMessageAsync(ServiceMessage serviceMessage, CancellationToken cancellationToken = default) => Task.FromResult(true);

        public Task<RefreshAuthResult> RefreshAuthAsync(RefreshAuthMessage message, HubServiceEndpoint preferredEndpoint = null, CancellationToken cancellationToken = default)
        {
            RefreshCallCount++;
            RefreshMessage = message;
            PreferredEndpoint = preferredEndpoint;
            RefreshCancellationToken = cancellationToken;
            return Task.FromResult(RefreshResult);
        }

        public Task<GetConnectionClaimsResult> GetConnectionClaimsAsync(GetConnectionClaimsMessage message, CancellationToken cancellationToken = default)
        {
            GetClaimsCallCount++;
            GetClaimsMessage = message;
            GetClaimsCancellationToken = cancellationToken;
            return Task.FromResult(ClaimsResult);
        }

        public IAsyncEnumerable<Page<SignalRGroupMember>> ListConnectionsInGroupAsync(string groupName, int? top = null, int? maxPageSize = null, string continuationToken = null, ulong? tracingId = null, CancellationToken token = default) => throw new NotSupportedException();
    }
}
#endif
