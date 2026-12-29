// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Security.Claims;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Connections.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Azure.SignalR.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Microsoft.Azure.SignalR;

internal class NegotiateHandler<THub> where THub : Hub
{
    private readonly IUserIdProvider _userIdProvider;

    private readonly IConnectionRequestIdProvider _connectionRequestIdProvider;

    private readonly Func<HttpContext, IEnumerable<Claim>> _claimsProvider;

    private readonly Func<HttpContext, bool> _diagnosticClientFilter;

    private readonly IServiceEndpointManager _endpointManager;

    private readonly IEndpointRouter _router;

    private readonly IBlazorDetector _blazorDetector;

    private readonly string _serverName;

    private readonly ServerStickyMode _mode;

    private readonly bool _enableDetailedErrors;

    private readonly int _endpointsCount;

    private readonly int? _maxPollInterval;

    private readonly int _customHandshakeTimeout;

    private readonly string _hubName;

    private readonly TimeSpan _accessTokenLifetime;

    private readonly ILogger<NegotiateHandler<THub>> _logger;

    private readonly Func<HttpContext, HttpTransportType> _transportTypeDetector;

#if NET6_0_OR_GREATER
    private readonly HttpConnectionDispatcherOptions _dispatcherOptions;
#endif
    private readonly ICultureFeatureManager _cultureFeatureManager;

    public NegotiateHandler(
        IOptions<HubOptions> globalHubOptions,
        IOptions<HubOptions<THub>> hubOptions,
        IServiceEndpointManager endpointManager,
        IEndpointRouter router,
        IUserIdProvider userIdProvider,
        IServerNameProvider nameProvider,
        IConnectionRequestIdProvider connectionRequestIdProvider,
        IOptions<ServiceOptions> options,
        IBlazorDetector blazorDetector,
#if NET6_0_OR_GREATER
        EndpointDataSource endpointDataSource,
#endif
        ICultureFeatureManager cultureFeatureManager,
        ILogger<NegotiateHandler<THub>> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _endpointManager = endpointManager ?? throw new ArgumentNullException(nameof(endpointManager));
        _router = router ?? throw new ArgumentNullException(nameof(router));
        _serverName = nameProvider?.GetName();
        _userIdProvider = userIdProvider ?? throw new ArgumentNullException(nameof(userIdProvider));
        _connectionRequestIdProvider = connectionRequestIdProvider ?? throw new ArgumentNullException(nameof(connectionRequestIdProvider));
        _claimsProvider = options?.Value?.ClaimsProvider;
        _diagnosticClientFilter = options?.Value?.DiagnosticClientFilter;
        _blazorDetector = blazorDetector ?? new DefaultBlazorDetector();
        _mode = options.Value.ServerStickyMode;
        _enableDetailedErrors = globalHubOptions.Value.EnableDetailedErrors == true;
        _endpointsCount = options.Value.Endpoints.Length;
        _maxPollInterval = options.Value.MaxPollIntervalInSeconds;
        _transportTypeDetector = options.Value.TransportTypeDetector;
        _customHandshakeTimeout = GetCustomHandshakeTimeout(hubOptions.Value.HandshakeTimeout ?? globalHubOptions.Value.HandshakeTimeout);
        _hubName = typeof(THub).Name;
        _accessTokenLifetime = options.Value.AccessTokenLifetime;
#if NET6_0_OR_GREATER
        _dispatcherOptions = GetDispatcherOptions(endpointDataSource, typeof(THub));
#endif
        _cultureFeatureManager = cultureFeatureManager ?? throw new ArgumentNullException(nameof(cultureFeatureManager));
    }

    public async Task<NegotiationResponse> Process(HttpContext context)
    {
        var claims = BuildClaims(context);
        var request = context.Request;
        var cultureFeature = context.Features.Get<IRequestCultureFeature>();
        var originalPath = GetOriginalPath(request.Path);
        var provider = _endpointManager.GetEndpointProvider(_router.GetNegotiateEndpoint(context, _endpointManager.GetEndpoints(_hubName)));

        if (provider == null)
        {
            return null;
        }

        var clientRequestId = _connectionRequestIdProvider.GetRequestId(context.TraceIdentifier);
        var queryString = NegotiateHandler<THub>.GetQueryString(
            request.QueryString.HasValue ? request.QueryString.Value.Substring(1) : null,
            clientRequestId
        );

        if (_blazorDetector.IsBlazor(_hubName) && cultureFeature != null && !_cultureFeatureManager.IsDefaultFeature(cultureFeature))
        {
            _cultureFeatureManager.TryAddCultureFeature(clientRequestId, cultureFeature);
        }

        TimeSpan? accessTokenLifetime = null;
#if NET11_0_OR_GREATER
        var dispatcherOptions = GetDispatcherOptions(context);
        if (dispatcherOptions.EnableAuthenticationRefresh
            && context.User?.Identity?.IsAuthenticated == true
            && !HasWindowsIdentity(context.User))
        {
            accessTokenLifetime = ComputeAccessTokenLifetime(GetAuthenticationExpiresOn(context, dispatcherOptions));
        }
#endif

        var response = new NegotiationResponse
        {
            Url = provider.GetClientEndpoint(_hubName, originalPath, queryString),
            AccessToken = await provider.GenerateClientAccessTokenAsync(
                _hubName,
                claims,
                accessTokenLifetime),
            // Need to set this even though it's technically protocol violation https://github.com/aspnet/SignalR/issues/2133
            AvailableTransports = new List<AvailableTransport>()
        };

#if NET11_0_OR_GREATER
        if (accessTokenLifetime.HasValue)
        {
            response.TokenLifetime = TimeSpan.FromSeconds(ComputeTokenLifetimeSeconds(accessTokenLifetime.Value));
        }
#endif

        return response;
    }

#if NET11_0_OR_GREATER
    /// <summary>
    /// Mints a refreshed client access token from the runtime-returned post-refresh claim set for the connection's owning endpoint.
    /// </summary>
    public async Task<(string AccessToken, int TokenLifetimeSeconds)> GenerateRefreshedAccessTokenAsync(
        HubServiceEndpoint endpoint, IReadOnlyList<Claim> claims, DateTimeOffset authenticationExpiresOn)
    {
        var provider = _endpointManager.GetEndpointProvider(endpoint);
        if (provider == null)
        {
            throw new AzureSignalRNotConnectedException();
        }

        var accessTokenLifetime = _accessTokenLifetime;
        var effectiveAuthenticationExpiresOn = ClaimsUtility.GetAuthenticationExpiration(claims)
            ?? (authenticationExpiresOn != DateTimeOffset.MaxValue ? authenticationExpiresOn : null);
        accessTokenLifetime = ComputeAccessTokenLifetime(effectiveAuthenticationExpiresOn);
        var accessToken = await provider.GenerateClientAccessTokenAsync(_hubName, claims, accessTokenLifetime);
        var tokenLifetimeSeconds = ComputeTokenLifetimeSeconds(accessTokenLifetime);
        return (accessToken, tokenLifetimeSeconds);
    }

    private TimeSpan ComputeAccessTokenLifetime(DateTimeOffset? authenticationExpiresOn)
    {
        var lifetime = _accessTokenLifetime;
        if (authenticationExpiresOn.HasValue && authenticationExpiresOn.Value != DateTimeOffset.MaxValue)
        {
            var untilExpire = authenticationExpiresOn.Value - DateTimeOffset.UtcNow;
            if (untilExpire < lifetime)
            {
                lifetime = untilExpire;
            }
        }
        return lifetime > TimeSpan.Zero ? lifetime : TimeSpan.Zero;
    }

    private static int ComputeTokenLifetimeSeconds(TimeSpan lifetime)
    {
        var seconds = (long)lifetime.TotalSeconds;
        return seconds <= 0 ? 0 : (seconds > int.MaxValue ? int.MaxValue : (int)seconds);
    }

    private static DateTimeOffset? GetAuthenticationExpiresOn(HttpContext context, HttpConnectionDispatcherOptions dispatcherOptions)
    {
        var authResultFeature = context.Features.Get<IAuthenticateResultFeature>();
        var expiration = authResultFeature?.AuthenticateResult?.Succeeded == true
            ? authResultFeature.AuthenticateResult.Properties.ExpiresUtc
            : null;
        if (dispatcherOptions.MaximumAuthenticationExpiration is not { } maximum)
        {
            return expiration;
        }

        var now = DateTimeOffset.UtcNow;
        var maximumExpiration = maximum >= DateTimeOffset.MaxValue - now
            ? DateTimeOffset.MaxValue
            : now + maximum;
        return expiration is null || expiration > maximumExpiration ? maximumExpiration : expiration;
    }

    internal static bool HasWindowsIdentity(ClaimsPrincipal user)
    {
        if (user == null)
        {
            return false;
        }
        foreach (var identity in user.Identities)
        {
            if (identity is System.Security.Principal.WindowsIdentity)
            {
                return true;
            }
        }
        return false;
    }

    internal bool IsAuthenticationRefreshEnabled(HttpContext context) =>
        GetDispatcherOptions(context).EnableAuthenticationRefresh;

    internal Func<AuthenticationRefreshContext, Task<bool>> GetAuthenticationRefreshCallback(HttpContext context) =>
        GetDispatcherOptions(context).OnAuthenticationRefresh;

    internal Claim[] BuildRefreshClaims(HttpContext context) => BuildClaims(context).ToArray();

    internal DateTimeOffset GetRefreshExpiration(HttpContext context) =>
        GetAuthenticationExpiresOn(context, GetDispatcherOptions(context)) ?? DateTimeOffset.MaxValue;
#endif

    private static string GetOriginalPath(string path)
    {
        path = path.TrimEnd('/');
        return path.EndsWith(Constants.Path.Negotiate)
            ? path.Substring(0, path.Length - Constants.Path.Negotiate.Length)
            : string.Empty;
    }

    private static string GetQueryString(string originalQueryString, string clientRequestId)
    {
        if (clientRequestId != null)
        {
            clientRequestId = WebUtility.UrlEncode(clientRequestId);
        }

        var queryString = $"{Constants.QueryParameter.ConnectionRequestId}={clientRequestId}";
        return originalQueryString != null
            ? $"{originalQueryString}&{queryString}"
            : queryString;
    }

    private IEnumerable<Claim> BuildClaims(HttpContext context)
    {
        // Make sticky mode required if detect using blazor
        var mode = _blazorDetector.IsBlazor(_hubName) ? ServerStickyMode.Required : _mode;
        var userId = _userIdProvider.GetUserId(new ServiceHubConnectionContext(context));
        var httpTransportType = _transportTypeDetector?.Invoke(context);
        var closeOnAuthenticationExpiration = false;
        var authenticationExpiresOn = default(DateTimeOffset?);
#if NET6_0_OR_GREATER
        var dispatcherOptions = GetDispatcherOptions(context);
        closeOnAuthenticationExpiration = dispatcherOptions.CloseOnAuthenticationExpiration;
        var authResultFeature = context.Features.Get<IAuthenticateResultFeature>();
        if (authResultFeature != null && authResultFeature.AuthenticateResult != null && authResultFeature.AuthenticateResult.Succeeded)
        {
#if NET11_0_OR_GREATER
            authenticationExpiresOn = dispatcherOptions.EnableAuthenticationRefresh
                ? GetAuthenticationExpiresOn(context, dispatcherOptions)
                : authResultFeature.AuthenticateResult.Properties.ExpiresUtc;
#else
            authenticationExpiresOn = authResultFeature.AuthenticateResult.Properties.ExpiresUtc;
#endif
        }
#endif
        return ClaimsUtility.BuildJwtClaims(context.User,
                                            userId,
                                            GetClaimsProvider(context),
                                            _serverName,
                                            mode,
                                            _enableDetailedErrors,
                                            _endpointsCount,
                                            _maxPollInterval,
                                            IsDiagnosticClient(context),
                                            _customHandshakeTimeout,
                                            httpTransportType,
                                            closeOnAuthenticationExpiration,
                                            authenticationExpiresOn);
    }

    private Func<IEnumerable<Claim>> GetClaimsProvider(HttpContext context)
    {
        if (_claimsProvider == null)
        {
            return null;
        }
        return () => _claimsProvider.Invoke(context);
    }

    private bool IsDiagnosticClient(HttpContext context)
    {
        return _diagnosticClientFilter != null && _diagnosticClientFilter(context);
    }

    private int GetCustomHandshakeTimeout(TimeSpan? handshakeTimeout)
    {
        if (!handshakeTimeout.HasValue)
        {
            Log.UseDefaultHandshakeTimeout(_logger);
            return Constants.Periods.DefaultHandshakeTimeout;
        }

        var timeout = (int)handshakeTimeout.Value.TotalSeconds;

        // use default handshake timeout
        if (timeout == Constants.Periods.DefaultHandshakeTimeout)
        {
            Log.UseDefaultHandshakeTimeout(_logger);
            return Constants.Periods.DefaultHandshakeTimeout;
        }

        // the custom handshake timeout is invalid, use default hanshake timeout instead
        if (timeout <= 0 || timeout > Constants.Periods.MaxCustomHandshakeTimeout)
        {
            Log.FailToSetCustomHandshakeTimeout(_logger, new ArgumentOutOfRangeException(nameof(handshakeTimeout)));
            return Constants.Periods.DefaultHandshakeTimeout;
        }

        // the custom handshake timeout is valid
        Log.SucceedToSetCustomHandshakeTimeout(_logger, timeout);
        return timeout;
    }

#if NET6_0_OR_GREATER
    private HttpConnectionDispatcherOptions GetDispatcherOptions(HttpContext context) =>
        context?.GetEndpoint()?.Metadata.GetMetadata<HttpConnectionDispatcherOptions>() ?? _dispatcherOptions;

    private static HttpConnectionDispatcherOptions GetDispatcherOptions(EndpointDataSource source, Type hubType)
    {
        foreach (var endpoint in source.Endpoints)
        {
            var metaData = endpoint.Metadata;
            if (metaData.GetMetadata<HubMetadata>()?.HubType == hubType)
            {
                var options = metaData.GetMetadata<HttpConnectionDispatcherOptions>();
                if (options != null)
                {
                    return options;
                }
            }
        }
        // It's not expected to go here in production environment. Return a value for test.
        return new();
    }
#endif

    private static class Log
    {
        private static readonly Action<ILogger, Exception> _useDefaultHandshakeTimeout =
            LoggerMessage.Define(LogLevel.Information, new EventId(0, "UseDefaultHandshakeTimeout"), "Use default handshake timeout.");

        private static readonly Action<ILogger, int, Exception> _succeedToSetCustomHandshakeTimeout =
            LoggerMessage.Define<int>(LogLevel.Information, new EventId(1, "SucceedToSetCustomHandshakeTimeout"), "Succeed to set custom handshake timeout: {timeout} seconds.");

        private static readonly Action<ILogger, Exception> _failToSetCustomHandshakeTimeout =
            LoggerMessage.Define(LogLevel.Warning, new EventId(2, "FailToSetCustomHandshakeTimeout"), $"Fail to set custom handshake timeout, use default handshake timeout {Constants.Periods.DefaultHandshakeTimeout} seconds instead. The range of custom handshake timeout should between 1 second to {Constants.Periods.MaxCustomHandshakeTimeout} seconds.");

        public static void UseDefaultHandshakeTimeout(ILogger logger)
        {
            _useDefaultHandshakeTimeout(logger, null);
        }

        public static void SucceedToSetCustomHandshakeTimeout(ILogger logger, int customHandshakeTimeout)
        {
            _succeedToSetCustomHandshakeTimeout(logger, customHandshakeTimeout, null);
        }

        public static void FailToSetCustomHandshakeTimeout(ILogger logger, Exception exception)
        {
            _failToSetCustomHandshakeTimeout(logger, exception);
        }
    }
}
