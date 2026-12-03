// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Azure.SignalR.Tests.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using Moq;

using Xunit;

namespace Microsoft.Azure.SignalR.Tests;

public class NegotiateMatcherPolicyFacts
{
    private const string DefaultConnectionString = "Endpoint=http://localhost;Port=8080;AccessKey=ABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789ABCDEFGH;Version=1.0;";

    [Fact]
    public async Task NegotiateMatcherPolicy_CachesReplacementPerRouteEndpoint_AndPreservesMetadata()
    {
        var policy = new NegotiateMatcherPolicy();
        var route1 = CreateNegotiateRouteEndpoint("/route1/negotiate", order: 1, displayName: "Route1", new RouteTagMetadata("route1"));
        var route2 = CreateNegotiateRouteEndpoint("/route2/negotiate", order: 2, displayName: "Route2", new RouteTagMetadata("route2"));
        var connectEndpoint = new RouteEndpoint(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse("/route1"),
            order: 0,
            new EndpointMetadataCollection(new HubMetadata(typeof(MultiRouteHub)), new RouteTagMetadata("connect")),
            displayName: "Connect");

        Assert.True(policy.AppliesToEndpoints(new Endpoint[] { connectEndpoint, route1 }));
        Assert.False(policy.AppliesToEndpoints(new Endpoint[] { connectEndpoint }));

        var candidates1 = new CandidateSet(
            new Endpoint[] { route1, connectEndpoint },
            new RouteValueDictionary[] { new(), new() },
            new int[] { 0, 0 });
        await policy.ApplyAsync(new DefaultHttpContext(), candidates1);

        var replaced1 = Assert.IsType<RouteEndpoint>(candidates1[0].Endpoint);
        Assert.NotSame(route1, replaced1);
        Assert.Equal("/route1/negotiate", replaced1.RoutePattern.RawText);
        Assert.Equal(1, replaced1.Order);
        Assert.Equal("Route1", replaced1.DisplayName);
        Assert.Equal("route1", replaced1.Metadata.GetMetadata<RouteTagMetadata>()?.Tag);
        Assert.Same(connectEndpoint, candidates1[1].Endpoint);

        var candidates1Repeat = new CandidateSet(
            new Endpoint[] { route1 },
            new RouteValueDictionary[] { new() },
            new int[] { 0 });
        await policy.ApplyAsync(new DefaultHttpContext(), candidates1Repeat);
        Assert.Same(replaced1, candidates1Repeat[0].Endpoint);

        var candidates2 = new CandidateSet(
            new Endpoint[] { route2 },
            new RouteValueDictionary[] { new() },
            new int[] { 0 });
        await policy.ApplyAsync(new DefaultHttpContext(), candidates2);

        var replaced2 = Assert.IsType<RouteEndpoint>(candidates2[0].Endpoint);
        Assert.NotSame(replaced1, replaced2);
        Assert.Equal("/route2/negotiate", replaced2.RoutePattern.RawText);
        Assert.Equal(2, replaced2.Order);
        Assert.Equal("Route2", replaced2.DisplayName);
        Assert.Equal("route2", replaced2.Metadata.GetMetadata<RouteTagMetadata>()?.Tag);
    }

    [Fact]
    public async Task NegotiateMatcherPolicy_DoesNotRetainDynamicRouteEndpoints()
    {
        var policy = new NegotiateMatcherPolicy();
        var (originalRef, replacementRef) = await ApplyTransientNegotiateEndpointAsync(policy);

        for (var i = 0; i < 3 && (originalRef.IsAlive || replacementRef.IsAlive); i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }

        Assert.False(originalRef.IsAlive);
        Assert.False(replacementRef.IsAlive);
        GC.KeepAlive(policy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MapHub_MultipleRoutesForSameHub_PreservesPerRouteConventions(bool requestFirstRouteFirst)
    {
        await using var app = await CreateMultiRouteAppAsync(enableAuthRefresh: false);
        using var client = app.GetTestClient();

        if (requestFirstRouteFirst)
        {
            var responseA = await client.PostAsync("/hub-a/negotiate?negotiateVersion=1", content: null);
            Assert.Equal(HttpStatusCode.OK, responseA.StatusCode);
            Assert.Equal("hub-a", await ReadRouteTagClaimAsync(responseA));

            var unauthenticatedResponseB = await client.PostAsync("/hub-b/negotiate?negotiateVersion=1", content: null);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedResponseB.StatusCode);
        }
        else
        {
            var unauthenticatedResponseB = await client.PostAsync("/hub-b/negotiate?negotiateVersion=1", content: null);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedResponseB.StatusCode);

            var responseA = await client.PostAsync("/hub-a/negotiate?negotiateVersion=1", content: null);
            Assert.Equal(HttpStatusCode.OK, responseA.StatusCode);
            Assert.Equal("hub-a", await ReadRouteTagClaimAsync(responseA));
        }

        using var authorizedRequestB = new HttpRequestMessage(HttpMethod.Post, "/hub-b/negotiate?negotiateVersion=1");
        authorizedRequestB.Headers.Add(TestHeaderAuthHandler.HeaderName, "role-b");
        var authorizedResponseB = await client.SendAsync(authorizedRequestB);
        Assert.Equal(HttpStatusCode.OK, authorizedResponseB.StatusCode);
        Assert.Equal("hub-b", await ReadRouteTagClaimAsync(authorizedResponseB));
    }

#if NET11_0_OR_GREATER
    [Fact]
    public async Task AuthRefreshMatcherPolicy_CachesReplacementPerRouteEndpoint_AndPreservesMetadata()
    {
        var policy = new AuthRefreshMatcherPolicy();
        var route1 = CreateRefreshRouteEndpoint("/route1/refresh", order: 1, displayName: "Refresh1", new RouteTagMetadata("route1"));
        var route2 = CreateRefreshRouteEndpoint("/route2/refresh", order: 2, displayName: "Refresh2", new RouteTagMetadata("route2"));
        var negotiateEndpoint = CreateNegotiateRouteEndpoint("/route1/negotiate", order: 0, displayName: "Negotiate1", new RouteTagMetadata("negotiate"));

        Assert.True(policy.AppliesToEndpoints(new Endpoint[] { negotiateEndpoint, route1 }));
        Assert.False(policy.AppliesToEndpoints(new Endpoint[] { negotiateEndpoint }));

        var candidates1 = new CandidateSet(
            new Endpoint[] { route1, negotiateEndpoint },
            new RouteValueDictionary[] { new(), new() },
            new int[] { 0, 0 });
        await policy.ApplyAsync(new DefaultHttpContext(), candidates1);

        var replaced1 = Assert.IsType<RouteEndpoint>(candidates1[0].Endpoint);
        Assert.NotSame(route1, replaced1);
        Assert.Equal("/route1/refresh", replaced1.RoutePattern.RawText);
        Assert.Equal(1, replaced1.Order);
        Assert.Equal("Refresh1", replaced1.DisplayName);
        Assert.Equal("route1", replaced1.Metadata.GetMetadata<RouteTagMetadata>()?.Tag);
        Assert.Same(negotiateEndpoint, candidates1[1].Endpoint);

        var candidates1Repeat = new CandidateSet(
            new Endpoint[] { route1 },
            new RouteValueDictionary[] { new() },
            new int[] { 0 });
        await policy.ApplyAsync(new DefaultHttpContext(), candidates1Repeat);
        Assert.Same(replaced1, candidates1Repeat[0].Endpoint);

        var candidates2 = new CandidateSet(
            new Endpoint[] { route2 },
            new RouteValueDictionary[] { new() },
            new int[] { 0 });
        await policy.ApplyAsync(new DefaultHttpContext(), candidates2);

        var replaced2 = Assert.IsType<RouteEndpoint>(candidates2[0].Endpoint);
        Assert.NotSame(replaced1, replaced2);
        Assert.Equal("/route2/refresh", replaced2.RoutePattern.RawText);
        Assert.Equal(2, replaced2.Order);
        Assert.Equal("Refresh2", replaced2.DisplayName);
        Assert.Equal("route2", replaced2.Metadata.GetMetadata<RouteTagMetadata>()?.Tag);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MapHub_MultipleRoutesForSameHub_RefreshPreservesPerRouteConventions(bool requestFirstRouteFirst)
    {
        await using var app = await CreateMultiRouteAppAsync(enableAuthRefresh: true);
        using var client = app.GetTestClient();

        // /hub-a allows anonymous at the route level, so missing connection token reaches RefreshHandler (400 BadRequest).
        // /hub-b requires "PolicyB" at the route level, so unauthenticated requests are rejected by AuthorizationMiddleware (401/403).
        if (requestFirstRouteFirst)
        {
            var responseA = await client.PostAsync("/hub-a/refresh", content: null);
            Assert.Equal(HttpStatusCode.BadRequest, responseA.StatusCode);

            var unauthenticatedResponseB = await client.PostAsync("/hub-b/refresh", content: null);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedResponseB.StatusCode);
        }
        else
        {
            var unauthenticatedResponseB = await client.PostAsync("/hub-b/refresh", content: null);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthenticatedResponseB.StatusCode);

            var responseA = await client.PostAsync("/hub-a/refresh", content: null);
            Assert.Equal(HttpStatusCode.BadRequest, responseA.StatusCode);
        }

        using var wrongRoleRequestB = new HttpRequestMessage(HttpMethod.Post, "/hub-b/refresh");
        wrongRoleRequestB.Headers.Add(TestHeaderAuthHandler.HeaderName, "role-a");
        var wrongRoleResponseB = await client.SendAsync(wrongRoleRequestB);
        Assert.Equal(HttpStatusCode.Forbidden, wrongRoleResponseB.StatusCode);

        using var authorizedRequestB = new HttpRequestMessage(HttpMethod.Post, "/hub-b/refresh");
        authorizedRequestB.Headers.Add(TestHeaderAuthHandler.HeaderName, "role-b");
        var authorizedResponseB = await client.SendAsync(authorizedRequestB);
        Assert.Equal(HttpStatusCode.BadRequest, authorizedResponseB.StatusCode);
    }

    private static RouteEndpoint CreateRefreshRouteEndpoint(string pattern, int order, string displayName, params object[] additionalMetadata)
    {
        var metadata = new List<object>
        {
            new HubMetadata(typeof(MultiRouteHub)),
            new AuthenticationRefreshMetadata(),
        };
        metadata.AddRange(additionalMetadata);
        return new RouteEndpoint(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse(pattern),
            order,
            new EndpointMetadataCollection(metadata),
            displayName);
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(WeakReference Original, WeakReference Replacement)> ApplyTransientNegotiateEndpointAsync(NegotiateMatcherPolicy policy)
    {
        var transientEndpoint = CreateNegotiateRouteEndpoint("/transient/negotiate", order: 0, displayName: "Transient", new RouteTagMetadata("transient"));
        var candidates = new CandidateSet(
            new Endpoint[] { transientEndpoint },
            new RouteValueDictionary[] { new() },
            new int[] { 0 });
        await policy.ApplyAsync(new DefaultHttpContext(), candidates);
        return (new WeakReference(transientEndpoint), new WeakReference(candidates[0].Endpoint));
    }

    private static RouteEndpoint CreateNegotiateRouteEndpoint(string pattern, int order, string displayName, params object[] additionalMetadata)
    {
        var metadata = new List<object>
        {
            new HubMetadata(typeof(MultiRouteHub)),
            new NegotiateMetadata(),
        };
        metadata.AddRange(additionalMetadata);
        return new RouteEndpoint(
            static _ => Task.CompletedTask,
            RoutePatternFactory.Parse(pattern),
            order,
            new EndpointMetadataCollection(metadata),
            displayName);
    }

    private static async Task<WebApplication> CreateMultiRouteAppAsync(bool enableAuthRefresh)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();

        builder.Services
            .AddAuthentication(TestHeaderAuthHandler.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TestHeaderAuthHandler>(TestHeaderAuthHandler.SchemeName, static _ => { });
        builder.Services.AddAuthorization(options =>
        {
            options.AddPolicy("PolicyB", policy => policy.RequireClaim(ClaimTypes.Role, "role-b"));
        });

        builder.Services
            .AddSignalR()
            .AddAzureSignalR(options =>
            {
                options.ConnectionString = DefaultConnectionString;
                options.ClaimsProvider = static context =>
                {
                    var routeTag = context.GetEndpoint()?.Metadata.GetMetadata<RouteTagMetadata>()?.Tag ?? string.Empty;
                    return new[] { new Claim("route_tag", routeTag) };
                };
            });

        builder.Services.AddSingleton(sp =>
            Mock.Of<IEndpointRouter>(r =>
                r.GetNegotiateEndpoint(It.IsAny<HttpContext>(), It.IsAny<IEnumerable<ServiceEndpoint>>()) ==
                sp.GetRequiredService<IServiceEndpointManager>().Endpoints.First().Value));
        builder.Services.AddSingleton<IServiceConnectionManager<MultiRouteHub>>(new TestServiceConnectionManager<MultiRouteHub>());
        builder.Services.AddSingleton<IServiceConnectionFactory>(new TestServiceConnectionFactory());

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapHub<MultiRouteHub>("/hub-a", options =>
        {
#if NET11_0_OR_GREATER
            options.EnableAuthenticationRefresh = enableAuthRefresh;
#else
            _ = enableAuthRefresh;
#endif
        })
        .AllowAnonymous()
        .WithMetadata(new RouteTagMetadata("hub-a"));

        app.MapHub<MultiRouteHub>("/hub-b", options =>
        {
#if NET11_0_OR_GREATER
            options.EnableAuthenticationRefresh = enableAuthRefresh;
#else
            _ = enableAuthRefresh;
#endif
        })
        .RequireAuthorization("PolicyB")
        .WithMetadata(new RouteTagMetadata("hub-b"));

        await app.StartAsync();
        return app;
    }

    private static async Task<string> ReadRouteTagClaimAsync(HttpResponseMessage response)
    {
        var payload = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(payload);
        var accessToken = doc.RootElement.GetProperty("accessToken").GetString();
        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(accessToken);
        return jwt.Claims.FirstOrDefault(c => c.Type == "route_tag")?.Value;
    }

    private sealed class MultiRouteHub : Hub
    {
    }

    private sealed class RouteTagMetadata
    {
        public RouteTagMetadata(string tag)
        {
            Tag = tag;
        }

        public string Tag { get; }
    }

    private sealed class TestHeaderAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "TestHeader";
        public const string HeaderName = "X-Test-Role";

#if NET8_0_OR_GREATER
        public TestHeaderAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder)
        {
        }
#else
        public TestHeaderAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            ILoggerFactory logger,
            UrlEncoder encoder,
            ISystemClock clock)
            : base(options, logger, encoder, clock)
        {
        }
#endif

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!Request.Headers.TryGetValue(HeaderName, out var roleValues) || string.IsNullOrEmpty(roleValues.ToString()))
            {
                return Task.FromResult(AuthenticateResult.NoResult());
            }

            var identity = new ClaimsIdentity(
                new[]
                {
                    new Claim(ClaimTypes.NameIdentifier, "test-user"),
                    new Claim(ClaimTypes.Role, roleValues.ToString()),
                },
                SchemeName);
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName);
            return Task.FromResult(AuthenticateResult.Success(ticket));
        }
    }
}
