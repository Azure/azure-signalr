// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;

using Microsoft.Azure.SignalR.Common;

namespace Microsoft.Azure.SignalR.Management;

/// <summary>
/// The exception thrown when a connection does not exist, has disconnected, or does not support the requested operation.
/// </summary>
public class AzureSignalRConnectionNotFoundException : AzureSignalRException
{
    internal const string DefaultMessage = "The target connection was not found, is disconnected, or uses an unsupported negotiate version.";

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureSignalRConnectionNotFoundException"/> class.
    /// </summary>
    public AzureSignalRConnectionNotFoundException()
        : base(DefaultMessage)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureSignalRConnectionNotFoundException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    public AzureSignalRConnectionNotFoundException(string message)
        : base(message)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="AzureSignalRConnectionNotFoundException"/> class.
    /// </summary>
    /// <param name="message">The error message.</param>
    /// <param name="innerException">The exception that caused this exception.</param>
    public AzureSignalRConnectionNotFoundException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
