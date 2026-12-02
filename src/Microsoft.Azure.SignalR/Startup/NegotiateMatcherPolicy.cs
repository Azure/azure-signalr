// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

#if !NETSTANDARD2_0
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Matching;
using Microsoft.AspNetCore.SignalR;

namespace Microsoft.Azure.SignalR
{
    internal class NegotiateMatcherPolicy : MatcherPolicy, IEndpointSelectorPolicy
    {
        private static readonly MethodInfo _createNegotiateEndpointCoreMethodInfo = typeof(NegotiateMatcherPolicy).GetMethod(nameof(CreateNegotiateEndpointCore), BindingFlags.NonPublic | BindingFlags.Static);
        private static readonly ConditionalWeakTable<RouteEndpoint, Endpoint>.CreateValueCallback _createNegotiateEndpointCallback = CreateNegotiateEndpoint;

        // This caches the replacement endpoints for negotiate per RouteEndpoint so they are not recomputed on every request
        private readonly ConditionalWeakTable<RouteEndpoint, Endpoint> _negotiateEndpointCache = new ConditionalWeakTable<RouteEndpoint, Endpoint>();

        public override int Order => 1;

        public bool AppliesToEndpoints(IReadOnlyList<Endpoint> endpoints)
        {
            foreach (var endpoint in endpoints)
            {
                var hubMetadata = endpoint.Metadata.GetMetadata<HubMetadata>();
                var negotiateMetadata = endpoint.Metadata.GetMetadata<NegotiateMetadata>();

                if (hubMetadata != null && negotiateMetadata != null)
                {
                    return true;
                }
            }

            return false;
        }

        public Task ApplyAsync(HttpContext httpContext, CandidateSet candidates)
        {
            for (var i = 0; i < candidates.Count; i++)
            {
                ref var candidate = ref candidates[i];
                // Only apply to RouteEndpoint
                if (candidate.Endpoint is RouteEndpoint routeEndpoint)
                {
                    var hubMetadata = routeEndpoint.Metadata.GetMetadata<HubMetadata>();
                    var negotiateMetadata = routeEndpoint.Metadata.GetMetadata<NegotiateMetadata>();
                    // Only replace the negotiate endpoint, leaving connect/refresh endpoints untouched.
                    if (hubMetadata != null && negotiateMetadata != null)
                    {
                        var newEndpoint = _negotiateEndpointCache.GetValue(routeEndpoint, _createNegotiateEndpointCallback);

                        candidates.ReplaceEndpoint(i, newEndpoint, candidate.Values);
                    }
                }
            }

            return Task.CompletedTask;
        }

        private static Endpoint CreateNegotiateEndpoint(RouteEndpoint routeEndpoint)
        {
            var hubMetadata = routeEndpoint.Metadata.GetMetadata<HubMetadata>();
            var genericMethodInfo = _createNegotiateEndpointCoreMethodInfo.MakeGenericMethod(hubMetadata.HubType);
            return (Endpoint)genericMethodInfo.Invoke(null, new object[] { routeEndpoint });
        }

        private static Endpoint CreateNegotiateEndpointCore<THub>(RouteEndpoint routeEndpoint) where THub : Hub
        {
            // Replaces the negotiate endpoint with one that does the service redirect
            var routeEndpointBuilder = new RouteEndpointBuilder(static async context =>
            {
                await ServiceRouteHelper.RedirectToService<THub>(context, null);
            },
            routeEndpoint.RoutePattern,
            routeEndpoint.Order);

            // Set DisplayName
            routeEndpointBuilder.DisplayName = routeEndpoint.DisplayName;

            // Preserve the metadata
            foreach (var metadata in routeEndpoint.Metadata)
            {
                routeEndpointBuilder.Metadata.Add(metadata);
            }

            return routeEndpointBuilder.Build();
        }
    }
}
#endif