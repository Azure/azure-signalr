// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;

using Microsoft.Azure.SignalR.Common;

namespace Microsoft.Azure.SignalR.Management;

/// <summary>
/// The exception thrown when refreshed authentication resolves to a different user than the existing connection.
/// </summary>
public class AzureSignalRConnectionUserMismatchException : AzureSignalRException
{
    internal const string DefaultMessage = "The refreshed token resolves to a different user.";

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
