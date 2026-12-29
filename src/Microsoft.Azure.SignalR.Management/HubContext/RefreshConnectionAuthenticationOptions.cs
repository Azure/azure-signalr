// Copyright (c) Microsoft. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.

using System;
using System.Collections.Generic;
using System.Security.Claims;

using Microsoft.Azure.SignalR.Common;

namespace Microsoft.Azure.SignalR.Management;

#nullable enable

/// <summary>
/// Configures a live connection authentication refresh operation.
/// </summary>
public sealed class RefreshConnectionAuthenticationOptions
{
    internal static readonly RefreshConnectionAuthenticationOptions Default = new();

    /// <summary>
    /// Gets or sets the new application authentication expiration deadline. When null, the existing deadline is preserved.
    /// </summary>
    public DateTimeOffset? AuthenticationExpiresOn { get; set; }

    /// <summary>
    /// Gets or sets the projected application claims. When null and <see cref="UserId"/> is set, only that user ID is submitted and the existing application claims are cleared.
    /// When both this property and <see cref="UserId"/> are null, no claims are submitted.
    /// </summary>
    public IEnumerable<Claim>? Claims { get; set; }

    /// <summary>
    /// Gets or sets the user ID represented by <see cref="Claims"/>. The value must match the existing connection user ID.
    /// A connection negotiated with a user ID must submit the same value on every authentication refresh.
    /// </summary>
    public string? UserId { get; set; }

    /// <summary>
    /// Gets or sets the maximum lifetime of the refreshed service access token. Default value is one hour.
    /// </summary>
    public TimeSpan TokenLifetime { get; set; } = Constants.Periods.DefaultAccessTokenLifetime;
}
