// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;
using NSubstitute.ExceptionExtensions;
using Player.Vm.Api.Domain.Models;
using Player.Vm.Api.Domain.Services;
using Player.Vm.Api.Features.Networks;
using Player.Vm.Api.Features.Vms;
using Player.Vm.Api.Infrastructure.Options;
using Player.Vm.Api.Tests.Support;
using AppSystemPermission = Player.Vm.Api.Infrastructure.Authorization.AppSystemPermission;
using VmEntity = Player.Vm.Api.Domain.Models.Vm;

namespace Player.Vm.Api.Tests.Domain.Services;

/// <summary>
/// What each xAPI statement says. Every emit swallows its own failures, so a wrong or missing statement is
/// silent in production, and these tests are the only thing that notices.
/// </summary>
public class XApiServiceTests : DatabaseTestBase
{
    private const string Extension = "https://crucible.sei.cmu.edu/xapi/extensions/";
    private const string PlayerApiUrl = "https://player.example.test/api";
    private const string ConsoleUiUrl = "https://console-ui.example.test";
    private const string VmUiUrl = "https://vm-ui.example.test";

    private readonly Guid _viewId = Guid.NewGuid();
    private readonly Guid _teamId = Guid.NewGuid();
    private readonly PlayerHarness _player;

    // Three hosts for the three UIs and another for Player API, so that a url built from the wrong option
    // shows up as the wrong host.
    private readonly XApiOptions _options = new()
    {
        Enabled = true,
        Endpoint = "https://lrs.example.test/xapi",
        Username = "xapi-user",
        Password = "xapi-password",
        IssuerUrl = "https://identity.example.test/realms/crucible",
        ApiUrl = "https://vm.example.test/api",
        PlayerApiUrl = PlayerApiUrl,
        PlayerUiUrl = "https://player-ui.example.test",
        VmUiUrl = VmUiUrl + "/",
        ConsoleUiUrl = ConsoleUiUrl + "/",
        Platform = "Crucible"
    };

    private readonly ConsoleUrlOptions _consoleUrls = new();

    public XApiServiceTests(DatabaseFixture fixture) : base(fixture)
    {
        _player = new PlayerHarness(Guid.NewGuid(), TestContext.Current.CancellationToken);
        Place(_teamId, "Blue Team", _viewId);

        // As ViewService answers: views in the order of the teams asked about, each once.
        _player.Views.GetViewIdsForTeams(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<IEnumerable<Guid>>()
                .Select(_player.Directory.ViewOf)
                .Where(x => x.HasValue)
                .Select(x => x.Value)
                .Distinct()
                .ToArray());
    }

    // ---- Consoles ----

    [Fact]
    public async Task A_console_opened_statement_names_the_console_the_view_and_the_actors_team()
    {
        var vm = await SeedVm(_teamId);

        await Service().TrackConsoleOpenedAsync(vm.Id, [_teamId], Ct);

        var (queued, statement) = await Stored();
        Assert.Equal("console-opened", queued.Verb);
        Assert.Equal(XApiQueueStatus.Pending, queued.Status);
        Assert.Equal($"https://vm.example.test/api/vms/{vm.Id}/console", queued.ActivityId);
        Assert.Equal(_viewId, queued.ViewId);
        Assert.Equal(_viewId.ToString(), Text(statement, "context.registration"));
        Assert.Equal($"{PlayerApiUrl}/views/{_viewId}", Text(statement, "context.contextActivities.parent[0].id"));
        Assert.Null(statement["result"]);
        AssertTeam(statement, _teamId, "Blue Team", _player.CallerId);
    }

    [Fact]
    public async Task A_console_closed_statement_carries_how_long_it_was_open_in_whole_seconds()
    {
        var vm = await SeedVm(_teamId);

        await Service().TrackConsoleClosedAsync(vm.Id, [_teamId], TimeSpan.FromSeconds(89.7654321), Ct);

        var (queued, statement) = await Stored();
        Assert.Equal("console-closed", queued.Verb);
        Assert.Equal("PT1M30S", Text(statement, "result.duration"));
    }

    /// <summary>
    /// Everyone who opens a Vm names the same activity, and an LRS keeps one definition per activity, so
    /// anything about the actor in there is overwritten by whoever comes next.
    /// </summary>
    [Fact]
    public async Task Actors_on_different_teams_send_one_definition_and_their_own_context_teams()
    {
        var redTeamId = Guid.NewGuid();
        Place(redTeamId, "Red Team", Guid.NewGuid());
        var vm = await SeedVm(_teamId, redTeamId);
        var service = Service();

        await service.TrackConsoleOpenedAsync(vm.Id, [_teamId], Ct);
        await service.TrackConsoleOpenedAsync(vm.Id, [redTeamId], Ct);

        var statements = await AllStored();
        Assert.True(JToken.DeepEquals(statements[0]["object"], statements[1]["object"]));
        Assert.Null(statements[0]["object"]["definition"]["extensions"][Extension + "active-team-ids"]);
        Assert.Equal(
            string.Join(",", new[] { _teamId, redTeamId }.Order()),
            statements[0]["object"]["definition"]["extensions"][Extension + "team-ids"].Value<string>());
        Assert.Equal(
            new[] { "Blue Team", "Red Team" },
            statements.Select(x => Text(x, "context.team.name")).Order());
    }

    /// <summary>context.team holds one team, so a user active on several has the full set beside it.</summary>
    [Fact]
    public async Task A_console_opened_as_two_teams_lists_both()
    {
        var redTeamId = Guid.NewGuid();
        Place(redTeamId, "Red Team", Guid.NewGuid());
        var vm = await SeedVm(_teamId, redTeamId);

        await Service().TrackConsoleOpenedAsync(vm.Id, [_teamId, redTeamId], Ct);

        var (_, statement) = await Stored();
        AssertTeam(statement, _teamId, "Blue Team", _player.CallerId);
        Assert.Equal(
            [$"{PlayerApiUrl}/teams/{_teamId}", $"{PlayerApiUrl}/teams/{redTeamId}"],
            statement.SelectTokens("context.contextActivities.other[*].id").Select(x => x.Value<string>()));
    }

    /// <summary>
    /// ViewService answers a team Player API cannot find with no view. Naming that team while registering
    /// against another team's view would describe two different teams.
    /// </summary>
    [Fact]
    public async Task A_team_player_cannot_find_is_passed_over_for_the_team_whose_view_is_registered()
    {
        var goneTeamId = Guid.NewGuid();
        _player.Views.GetInfoForTeams(Arg.Is<IEnumerable<Guid>>(x => x.Contains(goneTeamId)), Arg.Any<CancellationToken>())
            .Returns([new TeamInfo()]);
        var vm = await SeedVm(_teamId);

        await Service().TrackConsoleOpenedAsync(vm.Id, [goneTeamId, _teamId], Ct);

        var (queued, statement) = await Stored();
        Assert.Equal(_viewId, queued.ViewId);
        AssertTeam(statement, _teamId, "Blue Team", _player.CallerId);
    }

    // ---- The actor's team on Vm actions ----

    public static TheoryData<string> VmActions =>
    [
        "power-on", "power-off", "shutdown", "reboot", "snapshot-reverted", "snapshot-created",
        "snapshot-deleted", "iso-mounted", "network-changed", "vm-created", "vm-deleted"
    ];

    [Theory]
    [MemberData(nameof(VmActions))]
    public async Task A_vm_action_names_the_team_the_actor_is_on(string verb)
    {
        var vm = await SeedVm(_teamId);
        _player.Sees(_viewId, _teamId, canViewAllTeams: false, [_teamId]);

        await Track(Service(), verb, vm);

        var (queued, statement) = await Stored();
        Assert.Equal(verb, queued.Verb);
        Assert.Equal($"https://vm.example.test/api/vms/{vm.Id}/actions/{verb}", queued.ActivityId);
        Assert.Equal(_viewId, queued.ViewId);
        AssertTeam(statement, _teamId, "Blue Team", _player.CallerId);
    }

    /// <summary>
    /// Reverting to two snapshots names one activity, so which snapshot it was is on the statement: on the
    /// definition, an LRS would keep only the latest.
    /// </summary>
    [Fact]
    public async Task What_an_action_used_is_on_the_statement_and_not_the_shared_definition()
    {
        var vm = await SeedVm(_teamId);
        var service = Service();

        await service.TrackSnapshotRevertedAsync(vm.Id, "clean", Ct);
        await service.TrackSnapshotRevertedAsync(vm.Id, "baseline", Ct);

        var statements = await AllStored();
        Assert.True(JToken.DeepEquals(statements[0]["object"], statements[1]["object"]));
        Assert.Equal(
            new[] { "baseline", "clean" },
            statements.Select(x => x["context"]["extensions"][Extension + "snapshot"].Value<string>()).Order());
    }

    [Theory]
    [InlineData("power-on", "power-operation=PowerOn")]
    [InlineData("snapshot-created", "snapshot=clean")]
    [InlineData("iso-mounted", "iso=a.iso")]
    [InlineData("network-changed", "network-adapter=net0,network=vmbr1")]
    [InlineData("vm-created", "")]
    public async Task An_action_lists_what_it_used_on_the_context(string verb, string expected)
    {
        var vm = await SeedVm(_teamId);

        await Track(Service(), verb, vm);

        var (_, statement) = await Stored();
        var extensions = (JObject)statement["context"]["extensions"] ?? [];
        Assert.Equal(
            expected,
            string.Join(",", extensions.Properties().Select(x => $"{x.Name.Replace(Extension, "")}={x.Value}")));
    }

    /// <summary>
    /// The actor's own team rather than the Vm's: someone who can see the whole view acts on another team's
    /// Vm as the team they are on.
    /// </summary>
    [Fact]
    public async Task An_action_on_another_teams_vm_names_the_actors_team()
    {
        var staffTeamId = Guid.NewGuid();
        Place(staffTeamId, "White Cell", _viewId);
        var vm = await SeedVm(_teamId);
        _player.Sees(_viewId, staffTeamId, canViewAllTeams: true, [_teamId, staffTeamId]);

        await Service().TrackPowerOperationAsync(vm.Id, PowerOperation.PowerOn, Ct);

        AssertTeam((await Stored()).Statement, staffTeamId, "White Cell", _player.CallerId);
    }

    /// <summary>An administrator or a service account can act on a Vm in a view it has no team in.</summary>
    [Fact]
    public async Task An_action_by_someone_on_no_team_carries_the_view_and_no_team()
    {
        var vm = await SeedVm(_teamId);

        await Service().TrackPowerOperationAsync(vm.Id, PowerOperation.PowerOn, Ct);

        var (queued, statement) = await Stored();
        Assert.Equal(_viewId, queued.ViewId);
        Assert.Null(statement["context"]["team"]);
    }

    [Fact]
    public async Task A_failure_finding_the_team_costs_the_team_and_not_the_statement()
    {
        var vm = await SeedVm(_teamId);
        var players = Substitute.For<IPlayerService>();
        players.GetVisibilityContextAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("connection refused"));

        await Service(players).TrackPowerOperationAsync(vm.Id, PowerOperation.PowerOn, Ct);

        var (queued, statement) = await Stored();
        Assert.Equal(_viewId, queued.ViewId);
        Assert.Null(statement["context"]["team"]);
    }

    [Fact]
    public async Task A_failure_finding_the_view_costs_the_view_and_not_the_statement()
    {
        var vm = await SeedVm(_teamId);
        _player.Views.GetViewIdsForTeams(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("connection refused"));

        await Service().TrackPowerOperationAsync(vm.Id, PowerOperation.PowerOn, Ct);

        var (queued, statement) = await Stored();
        Assert.Null(queued.ViewId);
        Assert.Null(statement["context"]["registration"]);
    }

    /// <summary>The view goes with the team, so losing the team's name must not register another of the Vm's views.</summary>
    [Fact]
    public async Task A_failure_naming_the_team_keeps_the_view_the_team_is_in()
    {
        var otherTeamId = Guid.NewGuid();
        Place(otherTeamId, "Red Team", Guid.NewGuid());
        var vm = await SeedVm(otherTeamId, _teamId);
        _player.Views.GetViewIdsForTeams(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>())
            .Returns([_player.Directory.ViewOf(otherTeamId).Value, _viewId]);
        _player.Sees(_viewId, _teamId, canViewAllTeams: false, [_teamId]);
        _player.Views.GetInfoForTeams(Arg.Any<IEnumerable<Guid>>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new HttpRequestException("connection refused"));

        await Service().TrackPowerOperationAsync(vm.Id, PowerOperation.PowerOn, Ct);

        var (queued, statement) = await Stored();
        Assert.Equal(_viewId, queued.ViewId);
        Assert.Equal(_viewId.ToString(), Text(statement, "context.registration"));
        Assert.Equal(_teamId.ToString(), Text(statement, "context.team.account.name"));
    }

    /// <summary>Fetching a token for Player API blocks its thread and ignores cancellation.</summary>
    [Fact]
    public async Task A_lookup_that_ignores_the_timeout_is_not_waited_for()
    {
        var vm = await SeedVm(_teamId);
        using var release = new ManualResetEventSlim();
        var players = Substitute.For<IPlayerService>();
        players.GetVisibilityContextAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                release.Wait(TimeSpan.FromSeconds(30), CancellationToken.None);
                return VisibilityContext.Empty;
            });
        var started = Stopwatch.GetTimestamp();

        await Service(players).TrackPowerOperationAsync(vm.Id, PowerOperation.PowerOn, Ct);

        var elapsed = Stopwatch.GetElapsedTime(started);
        release.Set();
        Assert.InRange(elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20));
        await Stored();
    }

    /// <summary>
    /// A bulk operation tracks each Vm in turn before it answers, so a Player API that hangs may be waited
    /// for once and not once per Vm.
    /// </summary>
    [Fact]
    public async Task A_player_api_that_hangs_is_waited_for_once_and_every_statement_is_still_queued()
    {
        var vms = new[] { await SeedVm(_teamId), await SeedVm(_teamId), await SeedVm(_teamId) };
        var players = Substitute.For<IPlayerService>();
        players.GetVisibilityContextAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return VisibilityContext.Empty;
            });
        var service = Service(players);
        var started = Stopwatch.GetTimestamp();

        foreach (var vm in vms)
        {
            await service.TrackPowerOperationAsync(vm.Id, PowerOperation.PowerOn, Ct);
        }

        Assert.InRange(Stopwatch.GetElapsedTime(started), TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20));
        await players.Received(1).GetVisibilityContextAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        Assert.Equal(3, (await AllStored()).Length);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/player")]
    public async Task Without_a_usable_player_ui_url_the_team_is_left_out(string playerUiUrl)
    {
        _options.PlayerUiUrl = playerUiUrl;
        var vm = await SeedVm(_teamId);

        await Service().TrackConsoleOpenedAsync(vm.Id, [_teamId], Ct);

        var (queued, statement) = await Stored();
        Assert.Equal(_viewId, queued.ViewId);
        Assert.Null(statement["context"]["team"]);
    }

    // ---- Created and deleted Vms ----

    /// <summary>Through VmService, because the Vm's row and its teams are gone by the time it is tracked.</summary>
    [Fact]
    public async Task Creating_and_deleting_a_vm_each_queue_a_statement_describing_it()
    {
        _player.Grant(x => x.Holding(AppSystemPermission.ManageViews));
        var xApi = Service();
        var vms = new VmService(
            Db, _player.Service, _player.Views, _player.User, TestConsoleUrls.Options, Substitute.For<INetworkService>(), xApi);
        var id = Guid.NewGuid();

        await vms.CreateAsync(new VmCreateForm { Id = id, Name = "web-01", TeamIds = [_teamId] }, Ct);
        await vms.DeleteAsync(id, Ct);

        var statements = await AllStored();
        Assert.Equal(
            [$"{Extension.Replace("extensions", "verbs")}vm-created", $"{Extension.Replace("extensions", "verbs")}vm-deleted"],
            statements.Select(x => Text(x, "verb.id")).Order());
        Assert.All(statements, statement =>
        {
            var extensions = statement["object"]["definition"]["extensions"];
            Assert.Equal("web-01", extensions[Extension + "vm-name"].Value<string>());
            Assert.Equal(_teamId.ToString(), extensions[Extension + "team-ids"].Value<string>());
            Assert.Equal(_viewId.ToString(), Text(statement, "context.registration"));
        });

        // A deleted Vm has no console left to open.
        Assert.Equal(
            [null, $"{ConsoleUiUrl}/vm/{id}/console"],
            statements.Select(x => Text(x, "object.definition.moreInfo")).Order());
    }

    // ---- ISO files ----

    /// <summary>Uploading and deleting a file name one activity, so both have to describe it the same way.</summary>
    [Fact]
    public async Task Iso_statements_share_a_readable_definition_and_name_the_actors_team()
    {
        _player.Sees(_viewId, _teamId, canViewAllTeams: false, [_teamId]);
        var service = Service();

        await service.TrackIsoUploadedAsync(_viewId, "view", "training disc.iso", Ct);
        await service.TrackIsoDeletedAsync(_viewId, "view", "training disc.iso", Ct);

        var statements = await AllStored();
        Assert.Equal(2, statements.Length);
        Assert.True(JToken.DeepEquals(statements[0]["object"], statements[1]["object"]));
        Assert.Equal(
            $"https://vm.example.test/api/views/{_viewId}/isos/training%20disc.iso",
            Text(statements[0], "object.id"));
        Assert.Equal("ISO file in a Player view.", Text(statements[0], "object.definition.description.en-US"));
        Assert.All(statements, x => AssertTeam(x, _teamId, "Blue Team", _player.CallerId));
    }

    // ---- Following a user ----

    /// <summary>
    /// The team is the one being watched. The watcher is usually not on it, so they are not listed as a
    /// member of it.
    /// </summary>
    [Fact]
    public async Task A_followed_statement_names_the_followed_users_team_without_claiming_the_actor_is_on_it()
    {
        await Service().TrackUserFollowedAsync(Guid.NewGuid(), "Observed User", _viewId, _teamId, Ct);

        var (queued, statement) = await Stored();
        Assert.Equal("followed", queued.Verb);
        AssertTeam(statement, _teamId, "Blue Team", memberId: null);
    }

    [Fact]
    public async Task An_unfollowed_statement_carries_no_team()
    {
        await Service().TrackUserUnfollowedAsync(Guid.NewGuid(), "Observed User", _viewId, Ct);

        var (queued, statement) = await Stored();
        Assert.Equal("unfollowed", queued.Verb);
        Assert.Equal(_viewId, queued.ViewId);
        Assert.Null(statement["context"]["team"]);
    }

    /// <summary>
    /// Both name one activity, and unfollowing has no team to link with, so it sends no definition for an LRS
    /// to keep in place of the one following sent.
    /// </summary>
    [Fact]
    public async Task Unfollowing_names_the_followed_activity_without_redefining_it()
    {
        var userId = Guid.NewGuid();
        var service = Service();

        await service.TrackUserFollowedAsync(userId, "Ada", _viewId, _teamId, Ct);
        await service.TrackUserUnfollowedAsync(userId, "Ada", _viewId, Ct);

        var statements = await AllStored();
        var followed = Assert.Single(statements, x => x["context"]["team"] is not null);
        var unfollowed = Assert.Single(statements, x => x["context"]["team"] is null);
        Assert.Equal(Text(followed, "object.id"), Text(unfollowed, "object.id"));
        Assert.NotNull(followed["object"]["definition"]);
        Assert.Null(unfollowed["object"]["definition"]);
    }

    // ---- moreInfo ----

    [Fact]
    public async Task MoreInfo_opens_the_page_for_each_kind_of_activity()
    {
        var vm = await SeedVm(_teamId);
        var userId = Guid.NewGuid();

        Assert.Equal($"{ConsoleUiUrl}/vm/{vm.Id}/console", await MoreInfo(x => x.TrackConsoleOpenedAsync(vm.Id, [_teamId], Ct)));
        Assert.Equal($"{ConsoleUiUrl}/vm/{vm.Id}/console", await MoreInfo(x => x.TrackPowerOperationAsync(vm.Id, PowerOperation.Reboot, Ct)));
        Assert.Equal($"{ConsoleUiUrl}/user/{userId}/view/{_viewId}/console?teamId={_teamId}", await MoreInfo(x => x.TrackUserFollowedAsync(userId, "Ada", _viewId, _teamId, Ct)));
        Assert.Null(await MoreInfo(x => x.TrackUserUnfollowedAsync(userId, "Ada", _viewId, Ct)));
        Assert.Equal($"{VmUiUrl}/views/{_viewId}", await MoreInfo(x => x.TrackIsoUploadedAsync(_viewId, "view", "a.iso", Ct)));
    }

    /// <summary>A Vm's console is not always in the console UI at its default address.</summary>
    [Fact]
    public async Task A_vms_moreInfo_is_the_address_its_users_are_given()
    {
        var vm = await SeedVm(_teamId);
        _consoleUrls.Proxmox = new ProxmoxConsoleUrlOptions { Url = "https://proxmox-console.example.test" };

        Assert.Equal(
            $"https://proxmox-console.example.test/vm/{vm.Id}/console",
            await MoreInfo(x => x.TrackConsoleOpenedAsync(vm.Id, [_teamId], Ct)));

        await using (var context = NewContext())
        {
            await context.Vms.Where(x => x.Id == vm.Id)
                .ExecuteUpdateAsync(x => x.SetProperty(y => y.Url, "https://elsewhere.example.test/desktop"), Ct);
        }

        Db.ChangeTracker.Clear();

        Assert.Equal(
            "https://elsewhere.example.test/desktop",
            await MoreInfo(x => x.TrackConsoleOpenedAsync(vm.Id, [_teamId], Ct)));
    }

    /// <summary>
    /// A relative url is treated as unset. "/vm" parses as an absolute file url on Linux, so it is the case
    /// that would otherwise be recorded.
    /// </summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("/vm")]
    public async Task MoreInfo_is_left_out_when_its_ui_url_is_unset_or_relative(string url)
    {
        _options.ConsoleUiUrl = url;
        _options.VmUiUrl = url;
        _consoleUrls.Proxmox = new ProxmoxConsoleUrlOptions { Url = "https://proxmox-console.example.test" };
        var vm = await SeedVm(_teamId);

        Assert.Null(await MoreInfo(x => x.TrackConsoleOpenedAsync(vm.Id, [_teamId], Ct)));
        Assert.Null(await MoreInfo(x => x.TrackPowerOperationAsync(vm.Id, PowerOperation.Reboot, Ct)));
        Assert.Null(await MoreInfo(x => x.TrackUserFollowedAsync(Guid.NewGuid(), "Ada", _viewId, _teamId, Ct)));
        Assert.Null(await MoreInfo(x => x.TrackIsoUploadedAsync(_viewId, "view", "a.iso", Ct)));
    }

    /// <summary>The user's action has already happened, so a statement that cannot be stored must not fail it.</summary>
    [Theory]
    [MemberData(nameof(VmActions))]
    public async Task A_queue_that_fails_does_not_fail_the_action(string verb)
    {
        var vm = await SeedVm(_teamId);
        var queue = Substitute.For<IXApiQueueService>();
        queue.EnqueueAsync(Arg.Any<XApiQueuedStatementEntity>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("the database is down"));

        await Track(Service(queue: queue), verb, vm);

        await queue.Received(1).EnqueueAsync(Arg.Any<XApiQueuedStatementEntity>(), Arg.Any<CancellationToken>());
    }

    /// <summary>
    /// The queue shares the request's context, and VmHub saves the user's last Vm after recording the console,
    /// so a statement left pending there would fail that save.
    /// </summary>
    [Fact]
    public async Task A_statement_the_database_refuses_is_not_tried_again_by_the_actions_next_save()
    {
        var vm = await SeedVm(_teamId);
        var entity = Db.Model.FindEntityType(typeof(XApiQueuedStatementEntity));
#pragma warning disable EF1002 // the table name comes from the model
        await Db.Database.ExecuteSqlRawAsync($"DROP TABLE \"{entity.GetTableName()}\"", Ct);
#pragma warning restore EF1002

        await Service().TrackConsoleOpenedAsync(vm.Id, [_teamId], Ct);

        var next = new VmEntity { Id = Guid.NewGuid(), Name = "web-02" };
        Db.Vms.Add(next);
        await Db.SaveChangesAsync(Ct);

        await using var context = NewContext();
        Assert.True(await context.Vms.AnyAsync(x => x.Id == next.Id, Ct));
    }

    // ---- The configuration switch ----

    [Fact]
    public void IsConfigured_WhenEndpointOrCredentialsAreMissing_ReturnsFalse()
    {
        Assert.False(XApiService.IsConfigured(new XApiOptions
        {
            Enabled = true,
            ApiUrl = "https://vm.example.test/api",
            PlayerApiUrl = PlayerApiUrl
        }));
    }

    // ---- Helpers ----

    private XApiService Service(IPlayerService players = null, IXApiQueueService queue = null) =>
        new(
            Db,
            _player.Views,
            players ?? _player.Service,
            _player.User,
            _options,
            _consoleUrls,
            queue ?? new XApiQueueService(Db, NullLogger<XApiQueueService>.Instance),
            NullLogger<XApiService>.Instance);

    private void Place(Guid teamId, string name, Guid viewId)
    {
        _player.Directory.PlaceTeam(teamId, viewId, name);
        _player.Views.GetInfoForTeams(Arg.Is<IEnumerable<Guid>>(x => x.Contains(teamId)), Arg.Any<CancellationToken>())
            .Returns([new TeamInfo { TeamName = name, ViewId = viewId }]);
    }

    private async Task<VmEntity> SeedVm(params Guid[] teamIds)
    {
        var id = Guid.NewGuid();
        var vm = new VmEntity
        {
            Id = id,
            Name = "web-01",
            Type = VmType.Proxmox,
            VmTeams = [.. teamIds.Select(x => new VmTeam(x, id))]
        };
        await Seed(vm);
        return vm;
    }

    private static Task Track(XApiService service, string verb, VmEntity vm) => verb switch
    {
        "power-on" => service.TrackPowerOperationAsync(vm.Id, PowerOperation.PowerOn, Ct),
        "power-off" => service.TrackPowerOperationAsync(vm.Id, PowerOperation.PowerOff, Ct),
        "shutdown" => service.TrackPowerOperationAsync(vm.Id, PowerOperation.Shutdown, Ct),
        "reboot" => service.TrackPowerOperationAsync(vm.Id, PowerOperation.Reboot, Ct),
        "snapshot-reverted" => service.TrackSnapshotRevertedAsync(vm.Id, "clean", Ct),
        "snapshot-created" => service.TrackSnapshotCreatedAsync(vm.Id, "clean", Ct),
        "snapshot-deleted" => service.TrackSnapshotDeletedAsync(vm.Id, "clean", Ct),
        "iso-mounted" => service.TrackIsoMountedAsync(vm.Id, "a.iso", Ct),
        "network-changed" => service.TrackNetworkChangedAsync(vm.Id, "net0", "vmbr1", Ct),
        "vm-created" => service.TrackVmCreatedAsync(vm, Ct),
        "vm-deleted" => service.TrackVmDeletedAsync(vm, Ct),
        _ => throw new ArgumentOutOfRangeException(nameof(verb), verb, null)
    };

    /// <summary>The moreInfo of the one statement <paramref name="track"/> queues.</summary>
    private async Task<string> MoreInfo(Func<XApiService, Task> track)
    {
        await using (var context = NewContext())
        {
            await context.XApiQueuedStatements.ExecuteDeleteAsync(Ct);
        }

        await track(Service());
        return Text((await Stored()).Statement, "object.definition.moreInfo");
    }

    private async Task<(XApiQueuedStatementEntity Queued, JObject Statement)> Stored()
    {
        await using var context = NewContext();
        var queued = Assert.Single(await context.XApiQueuedStatements.ToListAsync(Ct));
        return (queued, JObject.Parse(queued.StatementJson));
    }

    private async Task<JObject[]> AllStored()
    {
        await using var context = NewContext();
        var queued = await context.XApiQueuedStatements.ToListAsync(Ct);
        return [.. queued.Select(x => JObject.Parse(x.StatementJson))];
    }

    private static string Text(JObject statement, string path) =>
        statement.SelectToken(path.Replace(".en-US", "['en-US']"))?.Value<string>();

    /// <summary>
    /// The account is what joins a team across Player API and this one, so its home page is asserted with it.
    /// </summary>
    private static void AssertTeam(JObject statement, Guid teamId, string name, Guid? memberId)
    {
        var team = statement["context"]["team"];
        Assert.NotNull(team);
        Assert.Equal("Group", team["objectType"].Value<string>());
        Assert.Equal(name, team["name"].Value<string>());
        Assert.Equal(teamId.ToString(), team["account"]["name"].Value<string>());
        Assert.Equal("https://player-ui.example.test/", team["account"]["homePage"].Value<string>());
        Assert.Equal(
            memberId.HasValue ? [memberId.ToString()] : [],
            (team["member"] ?? new JArray()).Select(x => x["account"]["name"].Value<string>()));
    }
}
