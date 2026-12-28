// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;

using Microsoft.Azure.SignalR.Common;

namespace Microsoft.Azure.SignalR.Management;

/// <summary>
/// The exception thrown when the connection has no user ID or refreshed authentication does not resolve to the same user ID.
/// </summary>
public class AzureSignalRConnectionUserMismatchException : AzureSignalRException
{
    internal const string DefaultMessage = "Authentication refresh was denied because the refreshed identity could not be matched to the connection's user. A matching nonempty user ID is required. Reconnect if the connection has no user ID.";

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureSignalRConnectionUserMismatchException"/> class.
    /// </summary>
    public AzureSignalRConnectionUserMismatchException()
        : base(DefaultMessage)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureSignalRConnectionUserMismatchException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    public AzureSignalRConnectionUserMismatchException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureSignalRConnectionUserMismatchException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this exception.</param>
    public AzureSignalRConnectionUserMismatchException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
