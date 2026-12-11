// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using Microsoft.AspNetCore.SignalR;
using Player.Vm.Api.Features.Vms.Hubs;

namespace Player.Vm.Api.Tests.Support;

/// <summary>
/// The package's <see cref="HubHarness"/>, with the hub's group sends going to a
/// <see cref="HubRecorder{THub}"/> of this test's own, which keeps them in one ordered log.
/// </summary>
/// <remarks>
/// For <c>VmHubPresenceTests</c> only. The presence broadcasts are asserted by their order across groups
/// (the first and the last <c>ActiveVirtualMachine</c> a hub sent, whichever groups they went to) and by
/// whether one send named several groups: <see cref="HubRecorder{THub}.Calls"/> holds one entry per send,
/// naming every group in it, which the harness's per-group proxies and <c>Sent&lt;T&gt;</c> do not
/// express. The group-membership tests use the harness directly (<c>JoinedGroups</c>, <c>LeftGroups</c>).
/// </remarks>
internal sealed class RecordingHubHarness
{
    public RecordingHubHarness(Guid userId, string userName = "test-user", string connectionId = HubHarness.ConnectionId)
    {
        Harness = new HubHarness(
            userId, new ClaimsPrincipalBuilder().WithUserId(userId).WithName(userName).Build(), connectionId);
        UserName = userName;

        Harness.Clients.Groups(Arg.Any<IReadOnlyList<string>>())
            .Returns(call => Recorder.Clients.Groups(call.Arg<IReadOnlyList<string>>()));
        Harness.Clients.Group(Arg.Any<string>())
            .Returns(call => Recorder.Clients.Group(call.Arg<string>()));
    }

    /// <summary>The harness underneath, for what this class does not wrap.</summary>
    public HubHarness Harness { get; }

    /// <summary>Every group send the hub made, in order (<c>Calls</c>, <c>CallsOf</c>, <c>Recipients</c>).</summary>
    public HubRecorder<VmHub> Recorder { get; } = new();

    public Guid UserId => Harness.UserId;

    public string UserName { get; }

    public T Attach<T>(T hub) where T : Hub => Harness.Attach(hub);
}
