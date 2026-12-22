// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Threading;
using System.Threading.Tasks;
using NSubstitute.ExceptionExtensions;
using Player.Vm.Api.Domain.Models;
using Player.Vm.Api.Domain.Proxmox.Services;
using Player.Vm.Api.Domain.Services;
using Player.Vm.Api.Domain.Vsphere.Services;
using Player.Vm.Api.Features.Networks;
using Player.Vm.Api.Features.Vms;
using Player.Vm.Api.Tests.Support;
using AppSystemPermission = Player.Vm.Api.Infrastructure.Authorization.AppSystemPermission;
using ProxmoxCommands = Player.Vm.Api.Features.Proxmox.Commands;
using VsphereCommands = Player.Vm.Api.Features.Vsphere;

namespace Player.Vm.Api.Tests.Features.Vms;

/// <summary>
/// Each snapshot command reports what it did to xAPI once the hypervisor has done it. The handlers are
/// constructed directly because the HTTP hosts run with xAPI off, where a missing call looks like a made one.
/// </summary>
public class SnapshotXApiTests : DatabaseTestBase
{
    private readonly PlayerHarness _player = new(Guid.NewGuid(), TestContext.Current.CancellationToken);
    private readonly IProxmoxService _proxmox = Substitute.For<IProxmoxService>();
    private readonly IVsphereService _vsphere = Substitute.For<IVsphereService>();
    private readonly IXApiService _xApi = Substitute.For<IXApiService>();

    public SnapshotXApiTests(DatabaseFixture fixture) : base(fixture)
    {
        _player.Grant(x => x.Holding(AppSystemPermission.RevertVms).Holding(AppSystemPermission.ViewVms));
    }

    [Fact]
    public async Task Proxmox_snapshot_commands_are_tracked()
    {
        var vm = TestData.ProxmoxVm(vmid: 101);
        await Seed(vm);
        var players = _player.Service;
        var vms = Vms(players);

        await new ProxmoxCommands.CreateSnapshot.Handler(Db, players, vms, _proxmox, _xApi)
            .Handle(new ProxmoxCommands.CreateSnapshot.Command { Id = vm.Id, SnapshotName = "new" }, Ct);
        await new ProxmoxCommands.DeleteSnapshot.Handler(Db, players, vms, _proxmox, _xApi)
            .Handle(new ProxmoxCommands.DeleteSnapshot.Command { Id = vm.Id, SnapshotName = "old" }, Ct);
        await new ProxmoxCommands.RevertSnapshot.Handler(Db, players, vms, _proxmox, _xApi)
            .Handle(new ProxmoxCommands.RevertSnapshot.Command { Id = vm.Id, SnapshotName = "clean" }, Ct);
        await new ProxmoxCommands.Revert.Handler(Db, players, vms, _proxmox, _xApi)
            .Handle(new ProxmoxCommands.Revert.Command { Id = vm.Id }, Ct);

        await AssertTracked(vm.Id);
    }

    [Fact]
    public async Task Vsphere_snapshot_commands_are_tracked()
    {
        var vm = TestData.VsphereVm(Guid.NewGuid());
        await Seed(vm);
        var players = _player.Service;
        var vms = Vms(players);

        await new VsphereCommands.CreateSnapshot.Handler(_vsphere, vms, players, _player.User, _player.Views, _xApi)
            .Handle(new VsphereCommands.CreateSnapshot.Command { Id = vm.Id, SnapshotName = "new" }, Ct);
        await new VsphereCommands.DeleteSnapshot.Handler(_vsphere, vms, players, _player.User, _player.Views, _xApi)
            .Handle(new VsphereCommands.DeleteSnapshot.Command { Id = vm.Id, SnapshotId = "old" }, Ct);
        await new VsphereCommands.RevertToSnapshot.Handler(_vsphere, vms, players, _player.User, _player.Views, _xApi)
            .Handle(new VsphereCommands.RevertToSnapshot.Command { Id = vm.Id, SnapshotId = "clean" }, Ct);
        await new VsphereCommands.Revert.Handler(_vsphere, vms, players, _player.User, _player.Views, _xApi)
            .Handle(new VsphereCommands.Revert.Command { Id = vm.Id }, Ct);

        await AssertTracked(vm.Id);
    }

    [Fact]
    public async Task A_revert_the_hypervisor_refuses_is_not_tracked()
    {
        var vm = TestData.VsphereVm(Guid.NewGuid());
        await Seed(vm);
        _vsphere.RevertToCurrentSnapshot(vm.Id).ThrowsAsync(new InvalidOperationException("no snapshot"));
        var players = _player.Service;

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new VsphereCommands.Revert.Handler(_vsphere, Vms(players), players, _player.User, _player.Views, _xApi)
                .Handle(new VsphereCommands.Revert.Command { Id = vm.Id }, Ct));

        Assert.Empty(_xApi.ReceivedCalls());
    }

    /// <summary>The snapshot exists by now, so the statement is not tied to a request that may have gone away.</summary>
    private async Task AssertTracked(Guid vmId)
    {
        await _xApi.Received(1).TrackSnapshotCreatedAsync(vmId, "new", CancellationToken.None);
        await _xApi.Received(1).TrackSnapshotDeletedAsync(vmId, "old", CancellationToken.None);
        await _xApi.Received(1).TrackSnapshotRevertedAsync(vmId, "clean", CancellationToken.None);
        await _xApi.Received(1).TrackPowerOperationAsync(vmId, PowerOperation.Revert, CancellationToken.None);
    }

    private VmService Vms(IPlayerService players) =>
        new(Db, players, _player.Views, _player.User, TestConsoleUrls.Options, Substitute.For<INetworkService>(), _xApi);
}
