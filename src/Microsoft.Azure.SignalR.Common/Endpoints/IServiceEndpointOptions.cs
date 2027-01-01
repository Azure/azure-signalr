// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

namespace Microsoft.Azure.SignalR
{
    internal interface IServiceEndpointOptions
    {
        ServiceEndpoint[] Endpoints { get; }
        bool EndpointsConfiguredExplicitly { get; }
        string ApplicationName { get; }
        string ConnectionString { get; }
        int InitialHubServerConnectionCount { get; }
        int? MaxHubServerConnectionCount { get; }
    }
}
