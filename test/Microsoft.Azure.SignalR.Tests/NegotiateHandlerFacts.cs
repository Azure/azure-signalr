// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Threading.Tasks;
using System.Web;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Azure.SignalR.Common;
using Microsoft.Azure.SignalR.Tests.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Moq;

using Xunit;

namespace Microsoft.Azure.SignalR.Tests;

public class NegotiateHandlerFacts
{
    private const string CustomClaimType = "custom.claim";

    private const string CustomUserId = "customUserId";

    private const string DefaultUserId = "nameId";

    private const string DefaultConnectionString = "Endpoint=https://localhost;AccessKey=fake_key;ClientEndpoint=http://redirect";

    private const string ConnectionString2 = "Endpoint=http://localhost2;AccessKey=fake_key;";

    private const string ConnectionString3 = "Endpoint=http://localhost3;AccessKey=fake_key;";

    private const string ConnectionString4 = "Endpoint=http://localhost4;AccessKey=fake_key;";

    private static readonly JwtSecurityTokenHandler JwtSecurityTokenHandler = new();

    public static IEnumerable<object[]> GetHttpContxtWithoutSuccessfulAuthExp()
    {
        yield return new object[] { new DefaultHttpContext() };

        var authSucceededWithoutExp = new DefaultHttpContext();
        authSucceededWithoutExp.Features.Set(Mock.Of<IAuthenticateResultFeature>(f => f.AuthenticateResult == AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(), "schema"))));
        yield return new object[] { authSucceededWithoutExp };

        var authFailedWithExp = new DefaultHttpContext();
        authFailedWithExp.Features.Set(Mock.Of<IAuthenticateResultFeature>(f => f.AuthenticateResult == AuthenticateResult.Fail("fail", new() { ExpiresUtc = DateTimeOffset.UtcNow })));
        yield return new object[] { authFailedWithExp };

        var authNoResult = new DefaultHttpContext();
        authNoResult.Features.Set(Mock.Of<IAuthenticateResultFeature>(f => f.AuthenticateResult == AuthenticateResult.NoResult()));
        yield return new object[] { authNoResult };
    }

    [Theory]
    [InlineData(typeof(CustomUserIdProvider), CustomUserId)]
    [InlineData(typeof(NullUserIdProvider), null)]
    [InlineData(typeof(DefaultUserIdProvider), DefaultUserId)]
    public async Task GenerateNegotiateResponseWithUserId(Type type, string expectedUserId)
    {
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection()
            .AddSignalR(o => o.EnableDetailedErrors = false)
            .AddAzureSignalR(
            o =>
            {
                o.ConnectionString = DefaultConnectionString;
                o.AccessTokenLifetime = TimeSpan.FromDays(1);
            })
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(typeof(IUserIdProvider), type)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(CustomClaimType, CustomUserId),
                new Claim(ClaimTypes.NameIdentifier, DefaultUserId),
                new Claim("custom", "custom"),
            }))
        };

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Hub>>();
        var negotiateResponse = await handler.Process(httpContext);

        Assert.NotNull(negotiateResponse);
        Assert.StartsWith("http://redirect/client/?hub=hub", negotiateResponse.Url);
        Assert.NotNull(negotiateResponse.AccessToken);
        Assert.Null(negotiateResponse.ConnectionId);
        Assert.Empty(negotiateResponse.AvailableTransports);

        var token = JwtSecurityTokenHandler.ReadJwtToken(negotiateResponse.AccessToken);
        Assert.Equal(expectedUserId, token.Claims.FirstOrDefault(x => x.Type == Constants.ClaimType.UserId)?.Value);
        Assert.Equal("custom", token.Claims.FirstOrDefault(x => x.Type == "custom")?.Value);
        Assert.Equal(TimeSpan.FromDays(1), token.ValidTo - token.ValidFrom);
        Assert.Null(token.Claims.FirstOrDefault(s => s.Type == Constants.ClaimType.ServerName));
        Assert.Null(token.Claims.FirstOrDefault(s => s.Type == Constants.ClaimType.ServerStickyMode));
        Assert.Null(token.Claims.FirstOrDefault(s => s.Type == Constants.ClaimType.EnableDetailedErrors));
    }

    [Fact]
    public async Task GenerateNegotiateResponseWithDiagnosticClient()
    {
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection()
            .AddSignalR(o => o.EnableDetailedErrors = false)
            .AddAzureSignalR(
            o =>
            {
                o.ConnectionString = DefaultConnectionString;
                o.AccessTokenLifetime = TimeSpan.FromDays(1);
                o.DiagnosticClientFilter = ctx => { return ctx.Request.Query["diag"].FirstOrDefault() != default; };
            })
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext();
        httpContext.Request.QueryString = new QueryString("?diag");
        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Hub>>();
        var negotiateResponse = await handler.Process(httpContext);

        Assert.NotNull(negotiateResponse);
        Assert.NotNull(negotiateResponse.AccessToken);

        var token = JwtSecurityTokenHandler.ReadJwtToken(negotiateResponse.AccessToken);
        var tc = token.Claims.FirstOrDefault(s => s.Type == Constants.ClaimType.DiagnosticClient);
        Assert.NotNull(tc);
        Assert.Equal("true", tc.Value);
    }

    [Fact]
    public async Task GenerateNegotiateResponseWithUserIdAndServerSticky()
    {
        var name = nameof(GenerateNegotiateResponseWithUserIdAndServerSticky);
        var serverNameProvider = new TestServerNameProvider(name);
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection()
            .AddSignalR(o => o.EnableDetailedErrors = true)
            .AddAzureSignalR(
            o =>
            {
                o.ServerStickyMode = ServerStickyMode.Required;
                o.ConnectionString = DefaultConnectionString;
                o.AccessTokenLifetime = TimeSpan.FromDays(1);
            })
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(typeof(IUserIdProvider), typeof(DefaultUserIdProvider))
            .AddSingleton(typeof(IServerNameProvider), serverNameProvider)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(CustomClaimType, CustomUserId),
                new Claim(ClaimTypes.NameIdentifier, DefaultUserId),
                new Claim("custom", "custom"),
            }))
        };

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Hub>>();
        var negotiateResponse = await handler.Process(httpContext);

        Assert.NotNull(negotiateResponse);
        Assert.NotNull(negotiateResponse.Url);
        Assert.NotNull(negotiateResponse.AccessToken);
        Assert.Null(negotiateResponse.ConnectionId);
        Assert.Empty(negotiateResponse.AvailableTransports);

        var token = JwtSecurityTokenHandler.ReadJwtToken(negotiateResponse.AccessToken);
        Assert.Equal(DefaultUserId, token.Claims.FirstOrDefault(x => x.Type == Constants.ClaimType.UserId)?.Value);
        Assert.Equal("custom", token.Claims.FirstOrDefault(x => x.Type == "custom")?.Value);
        Assert.Equal(TimeSpan.FromDays(1), token.ValidTo - token.ValidFrom);

        var serverName = token.Claims.FirstOrDefault(s => s.Type == Constants.ClaimType.ServerName)?.Value;
        Assert.Equal(name, serverName);
        var mode = token.Claims.FirstOrDefault(s => s.Type == Constants.ClaimType.ServerStickyMode)?.Value;
        Assert.Equal("Required", mode);
        Assert.Equal("True", token.Claims.FirstOrDefault(s => s.Type == Constants.ClaimType.EnableDetailedErrors)?.Value);
    }

    [Theory]
    [InlineData("/user/path/negotiate", "", "", "asrs.op=%2Fuser%2Fpath&asrs_request_id=")]
    [InlineData("/user/path/negotiate/", "", "a", "asrs.op=%2Fuser%2Fpath&asrs_request_id=a")]
    [InlineData("", "?customKey=customeValue", "?a=c", "customKey=customeValue&asrs_request_id=%3Fa%3Dc")]
    [InlineData("/user/path/negotiate", "?customKey=customeValue", "&", "asrs.op=%2Fuser%2Fpath&customKey=customeValue&asrs_request_id=%26")]
    public async Task GenerateNegotiateResponseWithPathAndQuery(string path, string queryString, string id, string expectedQueryString)
    {
        var requestIdProvider = new TestRequestIdProvider(id);
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection().AddSignalR()
            .AddAzureSignalR(o => o.ConnectionString = DefaultConnectionString)
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<IConnectionRequestIdProvider>(requestIdProvider)
            .BuildServiceProvider();

        var requestFeature = new HttpRequestFeature
        {
            Path = path,
            QueryString = queryString
        };
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(requestFeature);
        var httpContext = new DefaultHttpContext(features);

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);

        Assert.NotNull(negotiateResponse);
        Assert.EndsWith($"?hub=chat&{expectedQueryString}", negotiateResponse.Url);
    }

    [Theory]
    [InlineData("", "&", "?hub=chat&asrs_request_id=%26")]
    [InlineData("appName", "abc", "?hub=appname_chat&asrs_request_id=abc")]
    public async Task GenerateNegotiateResponseWithAppName(string appName, string id, string expectedResponse)
    {
        var requestIdProvider = new TestRequestIdProvider(id);
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection().AddSignalR()
            .AddAzureSignalR(o =>
            {
                o.ConnectionString = DefaultConnectionString;
                o.ApplicationName = appName;
            })
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<IConnectionRequestIdProvider>(requestIdProvider)
            .BuildServiceProvider();

        var requestFeature = new HttpRequestFeature
        {
        };
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(requestFeature);
        var httpContext = new DefaultHttpContext(features);

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);

        Assert.NotNull(negotiateResponse);
        Assert.EndsWith(expectedResponse, negotiateResponse.Url);
    }

    [Fact]
    public async Task GenerateNegotiateResponseWithNullTransportTypeProvider()
    {
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection().AddSignalR()
            .AddAzureSignalR(o => o.ConnectionString = DefaultConnectionString)
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .BuildServiceProvider();

        var httpContext = new DefaultHttpContext();
        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);

        Assert.NotNull(negotiateResponse);
        var token = JwtSecurityTokenHandler.ReadJwtToken(negotiateResponse.AccessToken);
        Assert.DoesNotContain(token.Claims, c => c.Type == Constants.ClaimType.HttpTransportType);
    }

    [Fact]
    public async Task GenerateNegotiateResponseWithTransportTypeProvider()
    {
        var authenticatedTransport = HttpTransports.All;
        var nonAuthenticatedTransport = HttpTransportType.WebSockets;
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection().AddSignalR()
            .AddAzureSignalR(o =>
            {
                o.ConnectionString = DefaultConnectionString;
                o.TransportTypeDetector = context => context.User.Identity.AuthenticationType == null ? nonAuthenticatedTransport : authenticatedTransport;
            })
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .BuildServiceProvider();

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Chat>>();

        var httpContext = new DefaultHttpContext() { User = new ClaimsPrincipal(new ClaimsIdentity("email")) };
        var negotiateResponse = await handler.Process(httpContext);
        Assert.NotNull(negotiateResponse);
        var token = JwtSecurityTokenHandler.ReadJwtToken(negotiateResponse.AccessToken);
        Assert.Equal("7", token.Claims.First(c => c.Type == Constants.ClaimType.HttpTransportType).Value);

        httpContext = new DefaultHttpContext() { User = new ClaimsPrincipal(new ClaimsIdentity(authenticationType: null)) };
        negotiateResponse = await handler.Process(httpContext);
        Assert.NotNull(negotiateResponse);
        token = JwtSecurityTokenHandler.ReadJwtToken(negotiateResponse.AccessToken);
        Assert.Equal("1", token.Claims.First(c => c.Type == Constants.ClaimType.HttpTransportType).Value);
    }

    [Theory]
    [InlineData(typeof(ConnectionIdUserIdProvider), ServiceHubConnectionContext.ConnectionIdUnavailableError)]
    [InlineData(typeof(ConnectionAbortedTokenUserIdProvider), ServiceHubConnectionContext.ConnectionAbortedUnavailableError)]
    [InlineData(typeof(ItemsUserIdProvider), ServiceHubConnectionContext.ItemsUnavailableError)]
    [InlineData(typeof(ProtocolUserIdProvider), ServiceHubConnectionContext.ProtocolUnavailableError)]
    public async Task CustomUserIdProviderAccessUnavailablePropertyThrowsException(Type type, string errorMessage)
    {
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection().AddSignalR()
            .AddAzureSignalR(o => o.ConnectionString = DefaultConnectionString)
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(typeof(IUserIdProvider), type)
            .BuildServiceProvider();

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Hub>>();
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal()
        };

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(async () => await handler.Process(httpContext));
        Assert.Equal(errorMessage, exception.Message);
    }

    [Fact]
    public async Task TestNegotiateHandlerWithMultipleEndpointsAndCustomerRouterAndAppName()
    {
        var requestIdProvider = new TestRequestIdProvider("a");
        var config = new ConfigurationBuilder().Build();
        var router = new TestCustomRouter();
        var serviceProvider = new ServiceCollection().AddSignalR()
            .AddAzureSignalR(o =>
            {
                o.ApplicationName = "testprefix";
                o.Endpoints = new ServiceEndpoint[]
                {
                    new(ConnectionString2),
                    new(ConnectionString3, name: "chosen"),
                    new(ConnectionString4),
                };
            })
            .Services
            .AddLogging()
            .AddSingleton<IEndpointRouter>(router)
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<IConnectionRequestIdProvider>(requestIdProvider)
            .BuildServiceProvider();

        var requestFeature = new HttpRequestFeature
        {
            Path = "/user/path/negotiate/",
            QueryString = "?endpoint=chosen"
        };

        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(requestFeature);
        var httpContext = new DefaultHttpContext(features);

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);

        Assert.NotNull(negotiateResponse);
        Assert.Equal($"http://localhost3/client/?hub=testprefix_chat&asrs.op=%2Fuser%2Fpath&endpoint=chosen&asrs_request_id=a", negotiateResponse.Url);
    }

    [Fact]
    public async Task TestNegotiateHandlerWithMultipleEndpointsAndCustomRouter()
    {
        var requestIdProvider = new TestRequestIdProvider("a");
        var config = new ConfigurationBuilder().Build();
        var router = new TestCustomRouter();
        var serviceProvider = new ServiceCollection().AddSignalR()
            .AddAzureSignalR(
            o => o.Endpoints = new ServiceEndpoint[]
            {
                new(ConnectionString2),
                new(ConnectionString3, name: "chosen"),
                new(ConnectionString4),
            })
            .Services
            .AddLogging()
            .AddSingleton<IEndpointRouter>(router)
            .AddSingleton<IConfiguration>(config)
            .AddSingleton<IConnectionRequestIdProvider>(requestIdProvider)
            .BuildServiceProvider();

        var requestFeature = new HttpRequestFeature
        {
            Path = "/user/path/negotiate/",
            QueryString = "?endpoint=chosen"
        };
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(requestFeature);
        var httpContext = new DefaultHttpContext(features);

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);

        Assert.NotNull(negotiateResponse);
        Assert.Equal($"http://localhost3/client/?hub=chat&asrs.op=%2Fuser%2Fpath&endpoint=chosen&asrs_request_id=a", negotiateResponse.Url);

        // With no query string should return 400
        requestFeature = new HttpRequestFeature
        {
            Path = "/user/path/negotiate/",
        };

        var responseFeature = new HttpResponseFeature();
        var responseBodyFeature = new StreamResponseBodyFeature(responseFeature.Body);
        features.Set<IHttpRequestFeature>(requestFeature);
        features.Set<IHttpResponseFeature>(responseFeature);
        features.Set<IHttpResponseBodyFeature>(responseBodyFeature);
        httpContext = new DefaultHttpContext(features);

        handler = serviceProvider.GetRequiredService<NegotiateHandler<Chat>>();
        negotiateResponse = await handler.Process(httpContext);

        Assert.Null(negotiateResponse);

        Assert.Equal(400, responseFeature.StatusCode);

        // With no query string should return 400
        requestFeature = new HttpRequestFeature
        {
            Path = "/user/path/negotiate/",
            QueryString = "?endpoint=notexists"
        };

        responseFeature = new HttpResponseFeature();
        responseBodyFeature = new StreamResponseBodyFeature(responseFeature.Body);
        features.Set<IHttpRequestFeature>(requestFeature);
        features.Set<IHttpResponseFeature>(responseFeature);
        features.Set<IHttpResponseBodyFeature>(responseBodyFeature);
        httpContext = new DefaultHttpContext(features);

        handler = serviceProvider.GetRequiredService<NegotiateHandler<Chat>>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.Process(httpContext));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TestNegotiateHandlerRespectClientRequestCulture(bool isBlazor)
    {
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection()
            .AddSignalR(o => o.EnableDetailedErrors = false)
            .AddAzureSignalR(
            o =>
            {
                o.ConnectionString = DefaultConnectionString;
                o.AccessTokenLifetime = TimeSpan.FromDays(1);
            })
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .BuildServiceProvider();

        var features = new FeatureCollection();
        var requestFeature = new HttpRequestFeature
        {
            Path = "/user/path/negotiate/",
            QueryString = "?endpoint=chosen"
        };
        features.Set<IHttpRequestFeature>(requestFeature);
        var httpCultureFeature = new RequestCultureFeature(
            new RequestCulture("ar-SA", "en-US"),
            new AcceptLanguageHeaderRequestCultureProvider()
        );
        features.Set<IRequestCultureFeature>(httpCultureFeature);

        var httpContext = new DefaultHttpContext(features);

        if (isBlazor)
        {
            var blazorDetector = serviceProvider.GetRequiredService<IBlazorDetector>();
            blazorDetector.TrySetBlazor(nameof(Hub), true);
        }

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Hub>>();
        var negotiateResponse = await handler.Process(httpContext);
        var requestId = HttpUtility
                            .ParseQueryString(negotiateResponse.Url)
                            .Get(Constants.QueryParameter.ConnectionRequestId);

        var cultureFeatureManager = serviceProvider.GetRequiredService<ICultureFeatureManager>();
        cultureFeatureManager.TryRemoveCultureFeature(requestId, out var actualCultureFeature);

        var expectedCultureFeature = isBlazor ? httpCultureFeature : null;
        Assert.Equal(expectedCultureFeature, actualCultureFeature);
    }

    [Theory]
    [InlineData(-10)]
    [InlineData(0)]
    [InlineData(500)]
    public void TestInvalidDisconnectTimeoutThrowsAfterBuild(int maxPollInterval)
    {
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection().AddSignalR()
            .AddAzureSignalR(o =>
            {
                o.ConnectionString = DefaultConnectionString;
                o.MaxPollIntervalInSeconds = maxPollInterval;
            })
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .BuildServiceProvider();

        Assert.Throws<AzureSignalRInvalidServiceOptionsException>(serviceProvider.GetRequiredService<NegotiateHandler<Hub>>);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(300)]
    public async Task TestNegotiateHandlerResponseContainsValidMaxPollInterval(int maxPollInterval)
    {
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection().AddSignalR()
            .AddAzureSignalR(o =>
            {
                o.ConnectionString = DefaultConnectionString;
                o.MaxPollIntervalInSeconds = maxPollInterval;
            })
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .BuildServiceProvider();

        var requestFeature = new HttpRequestFeature
        {
            Path = "/user/path/negotiate/",
            QueryString = "?endpoint=chosen"
        };
        var responseFeature = new HttpResponseFeature();
        var features = new FeatureCollection();
        features.Set<IHttpRequestFeature>(requestFeature);
        features.Set<IHttpResponseFeature>(responseFeature);
        var httpContext = new DefaultHttpContext(features);

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Hub>>();
        var response = await handler.Process(httpContext);

        Assert.Equal(200, responseFeature.StatusCode);

        var tokens = JwtTokenHelper.JwtHandler.ReadJwtToken(response.AccessToken);

        Assert.Contains(tokens.Claims, x => x.Type == Constants.ClaimType.MaxPollInterval && x.Value == maxPollInterval.ToString(CultureInfo.InvariantCulture));
    }

#if NET6_0_OR_GREATER

    [Fact]
    public async Task TestNegotiateHandlerReturnCloseOnAuthExpClaims()
    {
        using var app = await CreateSignalRServerAppWithCloseOnAuthExpAsync(true);
        var httpContext = new DefaultHttpContext();
        httpContext.SetEndpoint(GetHubEndpoint<Chat>(app));
        var expireUtc = DateTimeOffset.FromUnixTimeSeconds(0);
        httpContext.Features.Set(Mock.Of<IAuthenticateResultFeature>(f => f.AuthenticateResult == AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(), new AuthenticationProperties { ExpiresUtc = expireUtc }, "schema"))));
        var handler = app.Services.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);
        var tokens = JwtTokenHelper.JwtHandler.ReadJwtToken(negotiateResponse.AccessToken);
        Assert.Contains(tokens.Claims, c => c.Type == "asrs.s.coae" && c.Value == "true");
        Assert.Contains(tokens.Claims, c => c.Type == "asrs.s.aeo" && c.Value == "0");
        await app.StopAsync();
    }

    [Fact]
    public async Task TestNegotiateHandlerNotReturnCloseOnAuthExpClaimsWhenOptionIsFalse()
    {
        using var app = await CreateSignalRServerAppWithCloseOnAuthExpAsync(false);
        var httpContext = new DefaultHttpContext();
        httpContext.SetEndpoint(GetHubEndpoint<Chat>(app));
        var expireUtc = DateTimeOffset.FromUnixTimeSeconds(0);
        httpContext.Features.Set(Mock.Of<IAuthenticateResultFeature>(f => f.AuthenticateResult == AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(), new AuthenticationProperties { ExpiresUtc = expireUtc }, "schema"))));
        var handler = app.Services.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);
        var tokens = JwtTokenHelper.JwtHandler.ReadJwtToken(negotiateResponse.AccessToken);

        Assert.DoesNotContain(tokens.Claims, c => c.Type == "asrs.s.coae");
        Assert.DoesNotContain(tokens.Claims, c => c.Type == "asrs.s.aeo");
        await app.StopAsync();
    }

    [Fact]
    public async Task TestNegotiateHandlerUsesDefaultOptionsWhenContextHasNoEndpoint()
    {
        using var app = await CreateSignalRServerAppWithCloseOnAuthExpAsync(true);
        var httpContext = new DefaultHttpContext();
        var expireUtc = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        httpContext.Features.Set(Mock.Of<IAuthenticateResultFeature>(f => f.AuthenticateResult == AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(), new AuthenticationProperties { ExpiresUtc = expireUtc }, "schema"))));
        var handler = app.Services.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);
        var tokens = JwtTokenHelper.JwtHandler.ReadJwtToken(negotiateResponse.AccessToken);

        Assert.DoesNotContain(tokens.Claims, c => c.Type == Constants.ClaimType.CloseOnAuthExpiration);
        Assert.DoesNotContain(tokens.Claims, c => c.Type == Constants.ClaimType.AuthExpiresOn);
        await app.StopAsync();
    }

    [Theory]
    [MemberData(nameof(GetHttpContxtWithoutSuccessfulAuthExp))]
    public async Task TestNegotiateHandlerNotReturnCloseOnAuthExpClaimsWithoutAuthExp(HttpContext httpContext)
    {
        using var app = await CreateSignalRServerAppWithCloseOnAuthExpAsync(true);
        httpContext.SetEndpoint(GetHubEndpoint<Chat>(app));
        var expireUtc = DateTimeOffset.FromUnixTimeSeconds(0);
        var handler = app.Services.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);
        var tokens = JwtTokenHelper.JwtHandler.ReadJwtToken(negotiateResponse.AccessToken);

        Assert.DoesNotContain(tokens.Claims, c => c.Type == "asrs.s.coae");
        Assert.DoesNotContain(tokens.Claims, c => c.Type == "asrs.s.aeo");
        await app.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestNegotiateHandlerMultiRouteRespectsPerEndpointCloseOnAuthExp(bool firstRouteCloseOnAuthExp)
    {
        var expireUtc = DateTimeOffset.FromUnixTimeSeconds(1800000000);
        await using var app = await CreateMultiRouteTestServerAppAsync(
            TimeSpan.FromDays(1),
            endpoints =>
            {
                endpoints.MapHub<Chat>("/chat-a", o => o.CloseOnAuthenticationExpiration = firstRouteCloseOnAuthExp);
                endpoints.MapHub<Chat>("/chat-b", o => o.CloseOnAuthenticationExpiration = !firstRouteCloseOnAuthExp);
            });
        using var client = app.GetTestClient();

        var responseA = await SendAuthenticatedNegotiateAsync(client, "/chat-a/negotiate?negotiateVersion=1", expireUtc);
        var responseB = await SendAuthenticatedNegotiateAsync(client, "/chat-b/negotiate?negotiateVersion=1", expireUtc);

        var (enabledResponse, disabledResponse) = firstRouteCloseOnAuthExp
            ? (responseA, responseB)
            : (responseB, responseA);

        var enabledToken = JwtSecurityTokenHandler.ReadJwtToken(enabledResponse.AccessToken);
        Assert.Contains(enabledToken.Claims, c => c.Type == Constants.ClaimType.CloseOnAuthExpiration && c.Value == "true");
        Assert.Contains(enabledToken.Claims, c => c.Type == Constants.ClaimType.AuthExpiresOn && c.Value == "1800000000");

        var disabledToken = JwtSecurityTokenHandler.ReadJwtToken(disabledResponse.AccessToken);
        Assert.DoesNotContain(disabledToken.Claims, c => c.Type == Constants.ClaimType.CloseOnAuthExpiration);
        Assert.DoesNotContain(disabledToken.Claims, c => c.Type == Constants.ClaimType.AuthExpiresOn);
    }

#endif

#if NET11_0_OR_GREATER

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TestNegotiateHandlerCapsAccessTokenLifetimeOnlyWhenAuthenticationRefreshEnabled(bool enableAuthenticationRefresh)
    {
        var configuredLifetime = TimeSpan.FromDays(1);
        var authenticationLifetime = TimeSpan.FromMinutes(10);
        using var app = await CreateSignalRServerAppWithAuthenticationRefreshAsync(enableAuthenticationRefresh, configuredLifetime);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, DefaultUserId) },
            "TestAuth"));
        var httpContext = new DefaultHttpContext { User = principal };
        httpContext.SetEndpoint(GetHubEndpoint<Chat>(app));
        httpContext.Features.Set(Mock.Of<IAuthenticateResultFeature>(feature =>
            feature.AuthenticateResult == AuthenticateResult.Success(new AuthenticationTicket(
                principal,
                new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.Add(authenticationLifetime) },
                "TestAuth"))));
        var handler = app.Services.GetRequiredService<NegotiateHandler<Chat>>();

        var response = await handler.Process(httpContext);

        var token = JwtSecurityTokenHandler.ReadJwtToken(response.AccessToken);
        var actualLifetime = token.ValidTo - token.ValidFrom;
        var expectedLifetime = enableAuthenticationRefresh ? authenticationLifetime : configuredLifetime;
        Assert.InRange(actualLifetime, expectedLifetime - TimeSpan.FromSeconds(5), expectedLifetime + TimeSpan.FromSeconds(1));
        if (enableAuthenticationRefresh)
        {
            Assert.InRange(response.TokenLifetime.Value, authenticationLifetime - TimeSpan.FromSeconds(5), authenticationLifetime);
        }
        else
        {
            Assert.Null(response.TokenLifetime);
        }

        await app.StopAsync();
    }

    [Fact]
    public async Task TestGenerateRefreshedAccessTokenCapsTokenAndSchedulingLifetime()
    {
        var configuredLifetime = TimeSpan.FromDays(1);
        var authenticationLifetime = TimeSpan.FromMinutes(10);
        var authenticationExpiresOn = DateTimeOffset.UtcNow.Add(authenticationLifetime);
        using var app = await CreateSignalRServerAppWithAuthenticationRefreshAsync(true, configuredLifetime);
        var handler = app.Services.GetRequiredService<NegotiateHandler<Chat>>();
        var endpoint = app.Services.GetRequiredService<IServiceEndpointManager>().GetEndpoints(nameof(Chat))[0];
        var claims = new[]
        {
            new Claim(
                Constants.ClaimType.AuthExpiresOn,
                authenticationExpiresOn.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture)),
        };

        var (accessToken, tokenLifetimeSeconds) = await handler.GenerateRefreshedAccessTokenAsync(
            endpoint,
            claims,
            authenticationExpiresOn);

        var token = JwtSecurityTokenHandler.ReadJwtToken(accessToken);
        var actualLifetime = token.ValidTo - token.ValidFrom;
        Assert.InRange(actualLifetime, authenticationLifetime - TimeSpan.FromSeconds(5), authenticationLifetime + TimeSpan.FromSeconds(1));
        Assert.InRange(tokenLifetimeSeconds, (int)authenticationLifetime.TotalSeconds - 5, (int)authenticationLifetime.TotalSeconds);

        await app.StopAsync();
    }

    [Theory]
    [InlineData("not-a-unix-timestamp")]
    [InlineData("9223372036854775807")]
    public async Task TestGenerateRefreshedAccessTokenFallsBackForInvalidAuthenticationExpirationClaim(string expirationValue)
    {
        var configuredLifetime = TimeSpan.FromDays(1);
        var authenticationLifetime = TimeSpan.FromMinutes(10);
        var authenticationExpiresOn = DateTimeOffset.UtcNow.Add(authenticationLifetime);
        using var app = await CreateSignalRServerAppWithAuthenticationRefreshAsync(true, configuredLifetime);
        var handler = app.Services.GetRequiredService<NegotiateHandler<Chat>>();
        var endpoint = app.Services.GetRequiredService<IServiceEndpointManager>().GetEndpoints(nameof(Chat))[0];
        var claims = new[]
        {
            new Claim(Constants.ClaimType.AuthExpiresOn, expirationValue),
        };

        var (accessToken, tokenLifetimeSeconds) = await handler.GenerateRefreshedAccessTokenAsync(
            endpoint,
            claims,
            authenticationExpiresOn);

        var token = JwtSecurityTokenHandler.ReadJwtToken(accessToken);
        var actualLifetime = token.ValidTo - token.ValidFrom;
        Assert.InRange(actualLifetime, authenticationLifetime - TimeSpan.FromSeconds(5), authenticationLifetime + TimeSpan.FromSeconds(1));
        Assert.InRange(tokenLifetimeSeconds, (int)authenticationLifetime.TotalSeconds - 5, (int)authenticationLifetime.TotalSeconds);

        await app.StopAsync();
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, 2)]
    [InlineData(true, 10)]
    [InlineData(false, null)]
    [InlineData(false, 10)]
    public async Task TestNegotiateHandlerAppliesMaximumAuthenticationExpiration(bool enableAuthenticationRefresh, int? ticketLifetimeMinutes)
    {
        var configuredLifetime = TimeSpan.FromDays(1);
        var maximumAuthenticationExpiration = TimeSpan.FromMinutes(5);
        using var app = await CreateSignalRServerAppWithAuthenticationRefreshAsync(
            enableAuthenticationRefresh,
            configuredLifetime,
            maximumAuthenticationExpiration,
            closeOnAuthenticationExpiration: true);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, DefaultUserId) },
            "TestAuth"));
        var httpContext = new DefaultHttpContext { User = principal };
        httpContext.SetEndpoint(GetHubEndpoint<Chat>(app));
        var properties = new AuthenticationProperties
        {
            ExpiresUtc = ticketLifetimeMinutes.HasValue
                ? DateTimeOffset.UtcNow.AddMinutes(ticketLifetimeMinutes.Value)
                : null
        };
        httpContext.Features.Set(Mock.Of<IAuthenticateResultFeature>(feature =>
            feature.AuthenticateResult == AuthenticateResult.Success(new AuthenticationTicket(
                principal,
                properties,
                "TestAuth"))));
        var handler = app.Services.GetRequiredService<NegotiateHandler<Chat>>();

        var response = await handler.Process(httpContext);
        var token = JwtSecurityTokenHandler.ReadJwtToken(response.AccessToken);
        TimeSpan? expectedAuthenticationLifetime = ticketLifetimeMinutes.HasValue
            ? TimeSpan.FromMinutes(ticketLifetimeMinutes.Value)
            : null;
        if (enableAuthenticationRefresh && (expectedAuthenticationLifetime is null || expectedAuthenticationLifetime > maximumAuthenticationExpiration))
        {
            expectedAuthenticationLifetime = maximumAuthenticationExpiration;
        }
        if (expectedAuthenticationLifetime.HasValue)
        {
            var authExpiresOn = DateTimeOffset.FromUnixTimeSeconds(long.Parse(
                Assert.Single(token.Claims, claim => claim.Type == Constants.ClaimType.AuthExpiresOn).Value,
                CultureInfo.InvariantCulture));
            Assert.InRange(
                authExpiresOn - DateTimeOffset.UtcNow,
                expectedAuthenticationLifetime.Value - TimeSpan.FromSeconds(5),
                expectedAuthenticationLifetime.Value);
        }
        else
        {
            Assert.DoesNotContain(token.Claims, claim => claim.Type == Constants.ClaimType.AuthExpiresOn);
        }
        var expectedTokenLifetime = enableAuthenticationRefresh ? expectedAuthenticationLifetime.Value : configuredLifetime;
        Assert.InRange(token.ValidTo - token.ValidFrom, expectedTokenLifetime - TimeSpan.FromSeconds(5), expectedTokenLifetime + TimeSpan.FromSeconds(1));
        if (enableAuthenticationRefresh)
        {
            Assert.InRange(response.TokenLifetime.Value, expectedTokenLifetime - TimeSpan.FromSeconds(5), expectedTokenLifetime);
        }
        else
        {
            Assert.Null(response.TokenLifetime);
        }

        await app.StopAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestNegotiateHandlerMultiRouteRespectsPerEndpointAuthenticationRefreshOptions(bool mapRefreshEnabledFirst)
    {
        var configuredLifetime = TimeSpan.FromDays(1);
        var shortMaxExpiration = TimeSpan.FromMinutes(5);
        var longMaxExpiration = TimeSpan.FromMinutes(15);
        var ticketLifetime = TimeSpan.FromMinutes(30);

        await using var app = await CreateMultiRouteTestServerAppAsync(
            configuredLifetime,
            endpoints =>
            {
                if (mapRefreshEnabledFirst)
                {
                    endpoints.MapHub<Chat>("/chat-short", options =>
                    {
                        options.EnableAuthenticationRefresh = true;
                        options.MaximumAuthenticationExpiration = shortMaxExpiration;
                        options.CloseOnAuthenticationExpiration = true;
                    });
                    endpoints.MapHub<Chat>("/chat-disabled", options =>
                    {
                        options.EnableAuthenticationRefresh = false;
                        options.MaximumAuthenticationExpiration = TimeSpan.FromMinutes(1);
                        options.CloseOnAuthenticationExpiration = true;
                    });
                }
                else
                {
                    endpoints.MapHub<Chat>("/chat-disabled", options =>
                    {
                        options.EnableAuthenticationRefresh = false;
                        options.MaximumAuthenticationExpiration = TimeSpan.FromMinutes(1);
                        options.CloseOnAuthenticationExpiration = true;
                    });
                    endpoints.MapHub<Chat>("/chat-short", options =>
                    {
                        options.EnableAuthenticationRefresh = true;
                        options.MaximumAuthenticationExpiration = shortMaxExpiration;
                        options.CloseOnAuthenticationExpiration = true;
                    });
                }

                endpoints.MapHub<Chat>("/chat-long", options =>
                {
                    options.EnableAuthenticationRefresh = true;
                    options.MaximumAuthenticationExpiration = longMaxExpiration;
                    options.CloseOnAuthenticationExpiration = false;
                });
            });
        using var client = app.GetTestClient();
        var ticketExpiresUtc = DateTimeOffset.UtcNow.Add(ticketLifetime);

        var disabledResponse = await SendAuthenticatedNegotiateAsync(client, "/chat-disabled/negotiate?negotiateVersion=1", ticketExpiresUtc);
        Assert.Null(disabledResponse.TokenLifetime);
        var disabledToken = JwtSecurityTokenHandler.ReadJwtToken(disabledResponse.AccessToken);
        Assert.InRange(disabledToken.ValidTo - disabledToken.ValidFrom, configuredLifetime - TimeSpan.FromSeconds(10), configuredLifetime + TimeSpan.FromSeconds(5));
        Assert.Contains(disabledToken.Claims, c => c.Type == Constants.ClaimType.CloseOnAuthExpiration && c.Value == "true");
        var disabledAuthExp = DateTimeOffset.FromUnixTimeSeconds(long.Parse(
            Assert.Single(disabledToken.Claims, c => c.Type == Constants.ClaimType.AuthExpiresOn).Value,
            CultureInfo.InvariantCulture));
        Assert.Equal(ticketExpiresUtc.ToUnixTimeSeconds(), disabledAuthExp.ToUnixTimeSeconds());

        var shortResponse = await SendAuthenticatedNegotiateAsync(client, "/chat-short/negotiate?negotiateVersion=1", ticketExpiresUtc);
        Assert.NotNull(shortResponse.TokenLifetime);
        Assert.InRange(shortResponse.TokenLifetime.Value, shortMaxExpiration - TimeSpan.FromSeconds(10), shortMaxExpiration);
        var shortToken = JwtSecurityTokenHandler.ReadJwtToken(shortResponse.AccessToken);
        Assert.InRange(shortToken.ValidTo - shortToken.ValidFrom, shortMaxExpiration - TimeSpan.FromSeconds(10), shortMaxExpiration + TimeSpan.FromSeconds(5));
        Assert.Contains(shortToken.Claims, c => c.Type == Constants.ClaimType.CloseOnAuthExpiration && c.Value == "true");
        var shortAuthExp = DateTimeOffset.FromUnixTimeSeconds(long.Parse(
            Assert.Single(shortToken.Claims, c => c.Type == Constants.ClaimType.AuthExpiresOn).Value,
            CultureInfo.InvariantCulture));
        Assert.InRange(shortAuthExp - DateTimeOffset.UtcNow, shortMaxExpiration - TimeSpan.FromSeconds(10), shortMaxExpiration + TimeSpan.FromSeconds(2));

        var longResponse = await SendAuthenticatedNegotiateAsync(client, "/chat-long/negotiate?negotiateVersion=1", ticketExpiresUtc);
        Assert.NotNull(longResponse.TokenLifetime);
        Assert.InRange(longResponse.TokenLifetime.Value, longMaxExpiration - TimeSpan.FromSeconds(10), longMaxExpiration);
        var longToken = JwtSecurityTokenHandler.ReadJwtToken(longResponse.AccessToken);
        Assert.InRange(longToken.ValidTo - longToken.ValidFrom, longMaxExpiration - TimeSpan.FromSeconds(10), longMaxExpiration + TimeSpan.FromSeconds(5));
        Assert.DoesNotContain(longToken.Claims, c => c.Type == Constants.ClaimType.CloseOnAuthExpiration);
        Assert.DoesNotContain(longToken.Claims, c => c.Type == Constants.ClaimType.AuthExpiresOn);
    }

#endif

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TestNegotiateHandlerServerStickyRespectBlazor(bool isBlazor)
    {
        var hubName = typeof(Chat).Name;
        var blazorDetector = new DefaultBlazorDetector();
        var config = new ConfigurationBuilder().Build();
        var serviceProvider = new ServiceCollection()
            .AddSignalR(o => o.EnableDetailedErrors = true)
            .AddAzureSignalR(
            o =>
            {
                o.ServerStickyMode = ServerStickyMode.Preferred;
                o.ConnectionString = DefaultConnectionString;
            })
            .Services
            .AddLogging()
            .AddSingleton<IConfiguration>(config)
            .AddSingleton(typeof(IUserIdProvider), typeof(DefaultUserIdProvider))
            .AddSingleton(typeof(IBlazorDetector), blazorDetector)
            .BuildServiceProvider();

        blazorDetector.TrySetBlazor(hubName, isBlazor);
        var httpContext = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(new[]
            {
                new Claim(CustomClaimType, CustomUserId),
                new Claim(ClaimTypes.NameIdentifier, DefaultUserId),
                new Claim("custom", "custom"),
            }))
        };

        var handler = serviceProvider.GetRequiredService<NegotiateHandler<Chat>>();
        var negotiateResponse = await handler.Process(httpContext);

        Assert.NotNull(negotiateResponse);
        Assert.NotNull(negotiateResponse.Url);
        Assert.NotNull(negotiateResponse.AccessToken);
        Assert.Null(negotiateResponse.ConnectionId);
        Assert.Empty(negotiateResponse.AvailableTransports);

        var token = JwtSecurityTokenHandler.ReadJwtToken(negotiateResponse.AccessToken);

        var mode = token.Claims.FirstOrDefault(s => s.Type == Constants.ClaimType.ServerStickyMode)?.Value;
        if (isBlazor)
        {
            Assert.Equal("Required", mode);
        }
        else
        {
            Assert.Equal("Preferred", mode);
        }
        Assert.Equal("True", token.Claims.FirstOrDefault(s => s.Type == Constants.ClaimType.EnableDetailedErrors)?.Value);
    }

    private static async Task<WebApplication> CreateSignalRServerAppWithCloseOnAuthExpAsync(bool closeOnAuthExp)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR().AddAzureSignalR("Endpoint=http://localhost;Port=8080;AccessKey=ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ABCDEFGH;Version=1.0;");
        builder.Services.AddSingleton(sp => Mock.Of<IEndpointRouter>(r => r.GetNegotiateEndpoint(It.IsAny<HttpContext>(), It.IsAny<IEnumerable<ServiceEndpoint>>()) == sp.GetService<IServiceEndpointManager>().Endpoints.First().Value));
        builder.Services.AddSingleton<IServiceConnectionManager<Chat>>(new TestServiceConnectionManager<Chat>());
        builder.Services.AddSingleton<IServiceConnectionFactory>(new TestServiceConnectionFactory());
        var app = builder.Build();
        app.MapHub<Chat>("/chat", o => o.CloseOnAuthenticationExpiration = closeOnAuthExp);
        await app.StartAsync();
        return app;
    }

#if NET6_0_OR_GREATER
    private static Endpoint GetHubEndpoint<THub>(WebApplication app) where THub : Hub =>
        app.Services
            .GetRequiredService<EndpointDataSource>()
            .Endpoints
            .First(endpoint => endpoint.Metadata.GetMetadata<HubMetadata>()?.HubType == typeof(THub)
                && endpoint.Metadata.GetMetadata<HttpConnectionDispatcherOptions>() != null);

    private static async Task<WebApplication> CreateMultiRouteTestServerAppAsync(
        TimeSpan accessTokenLifetime,
        Action<WebApplication> mapEndpoints)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services
            .AddAuthentication(MultiRouteAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, MultiRouteAuthHandler>(MultiRouteAuthHandler.SchemeName, static _ => { });
        builder.Services.AddAuthorization();
        builder.Services.AddSignalR().AddAzureSignalR(options =>
        {
            options.ConnectionString = "Endpoint=http://localhost;Port=8080;AccessKey=ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ABCDEFGH;Version=1.0;";
            options.AccessTokenLifetime = accessTokenLifetime;
        });
        builder.Services.AddSingleton(sp => Mock.Of<IEndpointRouter>(router =>
            router.GetNegotiateEndpoint(It.IsAny<HttpContext>(), It.IsAny<IEnumerable<ServiceEndpoint>>()) == sp.GetRequiredService<IServiceEndpointManager>().Endpoints.First().Value));
        builder.Services.AddSingleton<IServiceConnectionManager<Chat>>(new TestServiceConnectionManager<Chat>());
        builder.Services.AddSingleton<IServiceConnectionFactory>(new TestServiceConnectionFactory());

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        mapEndpoints(app);
        await app.StartAsync();
        return app;
    }

    private static async Task<NegotiationResponse> SendAuthenticatedNegotiateAsync(
        HttpClient client,
        string requestUri,
        DateTimeOffset expiresUtc)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, requestUri);
        request.Headers.Add(MultiRouteAuthHandler.ExpiresHeaderName, expiresUtc.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadAsByteArrayAsync();
        return NegotiateProtocol.ParseResponse(payload);
    }

    private sealed class MultiRouteAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "MultiRouteTestAuth";
        public const string ExpiresHeaderName = "X-Test-Expires";

        public MultiRouteAuthHandler(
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
                new[] { new Claim(ClaimTypes.NameIdentifier, DefaultUserId) },
                SchemeName);
            var properties = new AuthenticationProperties
            {
                ExpiresUtc = DateTimeOffset.FromUnixTimeSeconds(unixSeconds),
            };
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), properties, SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
#endif

#if NET11_0_OR_GREATER
    private static async Task<WebApplication> CreateSignalRServerAppWithAuthenticationRefreshAsync(
        bool enableAuthenticationRefresh,
        TimeSpan accessTokenLifetime,
        TimeSpan? maximumAuthenticationExpiration = null,
        bool closeOnAuthenticationExpiration = false)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddSignalR().AddAzureSignalR(options =>
        {
            options.ConnectionString = "Endpoint=http://localhost;Port=8080;AccessKey=ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ABCDEFGH;Version=1.0;";
            options.AccessTokenLifetime = accessTokenLifetime;
        });
        builder.Services.AddSingleton(sp => Mock.Of<IEndpointRouter>(router =>
            router.GetNegotiateEndpoint(It.IsAny<HttpContext>(), It.IsAny<IEnumerable<ServiceEndpoint>>()) == sp.GetService<IServiceEndpointManager>().Endpoints.First().Value));
        builder.Services.AddSingleton<IServiceConnectionManager<Chat>>(new TestServiceConnectionManager<Chat>());
        builder.Services.AddSingleton<IServiceConnectionFactory>(new TestServiceConnectionFactory());
        var app = builder.Build();
        app.MapHub<Chat>("/chat", options =>
        {
            options.EnableAuthenticationRefresh = enableAuthenticationRefresh;
            options.MaximumAuthenticationExpiration = maximumAuthenticationExpiration;
            options.CloseOnAuthenticationExpiration = closeOnAuthenticationExpiration;
        });
        await app.StartAsync();
        return app;
    }
#endif

    private sealed class TestServerNameProvider : IServerNameProvider
    {
        private readonly string _serverName;

        public TestServerNameProvider(string serverName)
        {
            _serverName = serverName;
        }

        public string GetName()
        {
            return _serverName;
        }
    }

    private sealed class TestCustomRouter : EndpointRouterDecorator
    {
        public override ServiceEndpoint GetNegotiateEndpoint(HttpContext context, IEnumerable<ServiceEndpoint> endpoints)
        {
            var endpointName = context.Request.Query["endpoint"];
            if (endpointName.Count == 0)
            {
                context.Response.StatusCode = 400;
                var response = Encoding.UTF8.GetBytes("Invalid request");
                // In latest DefaultHttpContext, response body is set to null
                context.Response.Body = new MemoryStream();
                context.Response.Body.Write(response, 0, response.Length);
                return null;
            }

            return endpoints.First(s => s.Name == endpointName && s.Online);
        }
    }

    private sealed class CustomUserIdProvider : IUserIdProvider
    {
        public string GetUserId(HubConnectionContext connection)
        {
            return connection.GetHttpContext()?.User?.Claims?.First(c => c.Type == CustomClaimType)?.Value;
        }
    }

    private sealed class NullUserIdProvider : IUserIdProvider
    {
        public string GetUserId(HubConnectionContext connection)
        {
            return null;
        }
    }

    private sealed class ConnectionIdUserIdProvider : IUserIdProvider
    {
        public string GetUserId(HubConnectionContext connection)
        {
            return connection.ConnectionId;
        }
    }

    private sealed class ConnectionAbortedTokenUserIdProvider : IUserIdProvider
    {
        public string GetUserId(HubConnectionContext connection)
        {
            return connection.ConnectionAborted.IsCancellationRequested.ToString();
        }
    }

    private sealed class ItemsUserIdProvider : IUserIdProvider
    {
        public string GetUserId(HubConnectionContext connection)
        {
            return connection.Items.ToString();
        }
    }

    private sealed class ProtocolUserIdProvider : IUserIdProvider
    {
        public string GetUserId(HubConnectionContext connection)
        {
            return connection.Protocol.Name;
        }
    }

    private sealed class Chat : Hub
    {
    }
}
