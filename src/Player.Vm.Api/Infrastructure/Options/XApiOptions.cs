// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

namespace Player.Vm.Api.Infrastructure.Options;

public class XApiOptions
{
    public bool Enabled { get; set; }
    public string Endpoint { get; set; }
    public string Username { get; set; }
    public string Password { get; set; }
    public string IssuerUrl { get; set; }
    public string Platform { get; set; }
    public string ApiUrl { get; set; }
    public string PlayerApiUrl { get; set; }

    /// <summary>
    /// The Player UI, used as the home page of the team account on context.team. Must equal Player API's
    /// XApiOptions.UiUrl: the account identifies the team, so a different value makes one team look like two
    /// and splits team reporting. When unset, statements are sent without a team.
    /// </summary>
    public string PlayerUiUrl { get; set; }

    /// <summary>The VM UI, which an ISO statement links to. When unset, the link is left out.</summary>
    public string VmUiUrl { get; set; }

    /// <summary>The console UI, which a Vm or followed-user statement links to. When unset, the link is left out.</summary>
    public string ConsoleUiUrl { get; set; }

    public int RetentionDays { get; set; } = 7;
    public int ProcessingDelaySeconds { get; set; } = 5;
}
