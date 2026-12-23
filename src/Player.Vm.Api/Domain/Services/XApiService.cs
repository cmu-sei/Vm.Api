// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Player.Vm.Api.Data;
using Player.Vm.Api.Domain.Models;
using Player.Vm.Api.Infrastructure.Options;
using TinCan;
using VmEntity = Player.Vm.Api.Domain.Models.Vm;

namespace Player.Vm.Api.Domain.Services;

public interface IXApiService
{
    Task TrackConsoleOpenedAsync(Guid vmId, IEnumerable<Guid> activeTeamIds, CancellationToken ct = default);
    Task TrackConsoleClosedAsync(Guid vmId, IEnumerable<Guid> activeTeamIds, TimeSpan duration, CancellationToken ct = default);
    Task TrackPowerOperationAsync(Guid vmId, PowerOperation operation, CancellationToken ct = default);
    Task TrackSnapshotRevertedAsync(Guid vmId, string snapshot, CancellationToken ct = default);
    Task TrackSnapshotCreatedAsync(Guid vmId, string snapshot, CancellationToken ct = default);
    Task TrackSnapshotDeletedAsync(Guid vmId, string snapshot, CancellationToken ct = default);
    Task TrackVmCreatedAsync(VmEntity vm, CancellationToken ct = default);

    /// <summary>
    /// Takes the Vm rather than its id because its row is already gone. Its teams must have been loaded.
    /// </summary>
    Task TrackVmDeletedAsync(VmEntity vm, CancellationToken ct = default);

    Task TrackIsoMountedAsync(Guid vmId, string iso, CancellationToken ct = default);
    Task TrackIsoUploadedAsync(Guid viewId, string scope, string filename, CancellationToken ct = default);
    Task TrackIsoDeletedAsync(Guid viewId, string scope, string filename, CancellationToken ct = default);
    Task TrackNetworkChangedAsync(Guid vmId, string adapter, string network, CancellationToken ct = default);
    Task TrackUserFollowedAsync(Guid userId, string userName, Guid viewId, Guid teamId, CancellationToken ct = default);
    Task TrackUserUnfollowedAsync(Guid userId, string userName, Guid viewId, CancellationToken ct = default);
}

public class XApiService : IXApiService
{
    private const string ProfileActivityId = "https://crucible.sei.cmu.edu/xapi/profile/v1";
    private const string ConsoleOpenedVerbId = "https://crucible.sei.cmu.edu/xapi/verbs/console-opened";
    private const string ConsoleClosedVerbId = "https://crucible.sei.cmu.edu/xapi/verbs/console-closed";

    // These statements are written after the action they describe, while its caller still waits for a
    // response, so a Player API that is slow to answer may only hold that response up this long.
    private static readonly TimeSpan PlayerLookupTimeout = TimeSpan.FromSeconds(2);

    private readonly VmContext _context;
    private readonly IViewService _viewService;
    private readonly IPlayerService _playerService;
    private readonly ClaimsPrincipal _user;
    private readonly XApiOptions _options;
    private readonly ConsoleUrlOptions _consoleUrls;
    private readonly IXApiQueueService _queue;
    private readonly ILogger<XApiService> _logger;
    private bool _playerTimedOut;

    public XApiService(
        VmContext context,
        IViewService viewService,
        IPlayerService playerService,
        IPrincipal user,
        XApiOptions options,
        ConsoleUrlOptions consoleUrls,
        IXApiQueueService queue,
        ILogger<XApiService> logger)
    {
        _context = context;
        _viewService = viewService;
        _playerService = playerService;
        _user = user as ClaimsPrincipal;
        _options = options;
        _consoleUrls = consoleUrls;
        _queue = queue;
        _logger = logger;
    }

    public static bool IsConfigured(XApiOptions options) =>
        options.Enabled &&
        !string.IsNullOrWhiteSpace(options.Endpoint) &&
        !string.IsNullOrWhiteSpace(options.Username) &&
        !string.IsNullOrWhiteSpace(options.Password) &&
        !string.IsNullOrWhiteSpace(options.ApiUrl) &&
        !string.IsNullOrWhiteSpace(options.PlayerApiUrl);

    public Task TrackConsoleOpenedAsync(Guid vmId, IEnumerable<Guid> activeTeamIds, CancellationToken ct = default)
    {
        return TrackConsoleLifecycleAsync(vmId, activeTeamIds, ConsoleOpenedVerbId, "opened", "console-opened", null, ct);
    }

    public Task TrackConsoleClosedAsync(Guid vmId, IEnumerable<Guid> activeTeamIds, TimeSpan duration, CancellationToken ct = default)
    {
        return TrackConsoleLifecycleAsync(vmId, activeTeamIds, ConsoleClosedVerbId, "closed", "console-closed", duration, ct);
    }

    private async Task TrackConsoleLifecycleAsync(
        Guid vmId,
        IEnumerable<Guid> activeTeamIds,
        string verbId,
        string verbDisplay,
        string verb,
        TimeSpan? duration,
        CancellationToken ct)
    {
        try
        {
            await EnqueueConsoleLifecycleAsync(vmId, activeTeamIds, verbId, verbDisplay, verb, duration, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to queue xAPI {Verb} event for VM {VmId}.", verb, vmId);
        }
    }

    public Task TrackPowerOperationAsync(Guid vmId, PowerOperation operation, CancellationToken ct = default) =>
        TrackVmActionAsync(
            vmId,
            operation switch
            {
                PowerOperation.PowerOn => "power-on",
                PowerOperation.PowerOff => "power-off",
                PowerOperation.Shutdown => "shutdown",
                PowerOperation.Reboot => "reboot",
                PowerOperation.Revert => "snapshot-reverted",
                _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
            },
            operation switch
            {
                PowerOperation.PowerOn => "powered on",
                PowerOperation.PowerOff => "powered off",
                PowerOperation.Shutdown => "shutdown requested",
                PowerOperation.Reboot => "reboot requested",
                PowerOperation.Revert => "snapshot reverted",
                _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
            },
            operation switch
            {
                PowerOperation.PowerOn => "Power On",
                PowerOperation.PowerOff => "Power Off",
                PowerOperation.Shutdown => "Shutdown",
                PowerOperation.Reboot => "Reboot",
                PowerOperation.Revert => "Snapshot Revert",
                _ => throw new ArgumentOutOfRangeException(nameof(operation), operation, null)
            },
            new Dictionary<string, string>
            {
                ["power-operation"] = operation.ToString()
            },
            ct);

    public Task TrackSnapshotRevertedAsync(Guid vmId, string snapshot, CancellationToken ct = default) =>
        TrackSnapshotActionAsync(vmId, snapshot, "snapshot-reverted", "snapshot reverted", "Snapshot Revert", ct);

    public Task TrackSnapshotCreatedAsync(Guid vmId, string snapshot, CancellationToken ct = default) =>
        TrackSnapshotActionAsync(vmId, snapshot, "snapshot-created", "snapshot created", "Snapshot Create", ct);

    public Task TrackSnapshotDeletedAsync(Guid vmId, string snapshot, CancellationToken ct = default) =>
        TrackSnapshotActionAsync(vmId, snapshot, "snapshot-deleted", "snapshot deleted", "Snapshot Delete", ct);

    private Task TrackSnapshotActionAsync(
        Guid vmId,
        string snapshot,
        string action,
        string verbDisplay,
        string activityName,
        CancellationToken ct) =>
        TrackVmActionAsync(
            vmId,
            action,
            verbDisplay,
            activityName,
            new Dictionary<string, string>
            {
                ["snapshot"] = snapshot
            },
            ct);

    public Task TrackVmCreatedAsync(VmEntity vm, CancellationToken ct = default) =>
        TrackVmActionAsync(
            vm.Id,
            _ => Task.FromResult(vm),
            "vm-created",
            "created",
            "Create",
            new Dictionary<string, string>(),
            hasConsole: true,
            ct);

    public Task TrackVmDeletedAsync(VmEntity vm, CancellationToken ct = default) =>
        TrackVmActionAsync(
            vm.Id,
            _ => Task.FromResult(vm),
            "vm-deleted",
            "deleted",
            "Delete",
            new Dictionary<string, string>(),
            hasConsole: false,
            ct);

    public Task TrackIsoMountedAsync(Guid vmId, string iso, CancellationToken ct = default) =>
        TrackVmActionAsync(
            vmId,
            "iso-mounted",
            "ISO mounted",
            "ISO Mount",
            new Dictionary<string, string>
            {
                ["iso"] = iso
            },
            ct);

    public Task TrackIsoUploadedAsync(Guid viewId, string scope, string filename, CancellationToken ct = default) =>
        TrackViewIsoActionAsync(viewId, "iso-uploaded", "ISO uploaded", scope, filename, ct);

    public Task TrackIsoDeletedAsync(Guid viewId, string scope, string filename, CancellationToken ct = default) =>
        TrackViewIsoActionAsync(viewId, "iso-deleted", "ISO deleted", scope, filename, ct);

    public Task TrackNetworkChangedAsync(Guid vmId, string adapter, string network, CancellationToken ct = default) =>
        TrackVmActionAsync(
            vmId,
            "network-changed",
            "network changed",
            "Network Change",
            new Dictionary<string, string>
            {
                ["network-adapter"] = adapter,
                ["network"] = network
            },
            ct);

    public Task TrackUserFollowedAsync(
        Guid userId,
        string userName,
        Guid viewId,
        Guid teamId,
        CancellationToken ct = default) =>
        TrackUserFollowAsync(userId, userName, viewId, teamId, "followed", "followed", ct);

    public Task TrackUserUnfollowedAsync(
        Guid userId,
        string userName,
        Guid viewId,
        CancellationToken ct = default) =>
        TrackUserFollowAsync(userId, userName, viewId, null, "unfollowed", "stopped following", ct);

    private async Task TrackUserFollowAsync(
        Guid userId,
        string userName,
        Guid viewId,
        Guid? teamId,
        string action,
        string verbDisplay,
        CancellationToken ct)
    {
        try
        {
            if (!IsConfigured(_options))
            {
                return;
            }

            var actor = CreateActor();
            if (actor is null)
            {
                _logger.LogWarning(
                    "Skipping xAPI user follow action {Action} because the authenticated user has no subject or issuer claim.",
                    action);
                return;
            }

            var extensions = new JObject
            {
                ["https://crucible.sei.cmu.edu/xapi/extensions/followed-user-id"] = userId.ToString()
            };
            if (teamId.HasValue)
            {
                extensions["https://crucible.sei.cmu.edu/xapi/extensions/followed-team-id"] = teamId.Value.ToString();
            }

            var name = new LanguageMap();
            name.Add("en-US", $"{userName ?? userId.ToString()} Console");

            var description = new LanguageMap();
            description.Add("en-US", "Virtual machine console followed by a user.");

            var activity = new Activity
            {
                Id = $"{_options.ApiUrl.TrimEnd('/')}/views/{viewId}/users/{userId}/console",
                Definition = new ActivityDefinition
                {
                    Type = new Uri("http://activitystrea.ms/schema/1.0/application"),
                    Name = name,
                    Description = description,
                    MoreInfo = BuildMoreInfo(_options.ConsoleUiUrl, $"/user/{userId}/view/{viewId}/console?teamId={teamId}"),
                    Extensions = new TinCan.Extensions(extensions)
                }
            };

            // Unfollowing is not told the team, which the link needs. It names the activity by id alone, because an
            // LRS may keep the latest definition and this one would replace what following sent with less.
            if (!teamId.HasValue)
            {
                activity.Definition = null;
            }

            // The team being watched, which need not be one the watcher is on, so no member is claimed.
            // Unfollowing is not told the team, so it carries none.
            var team = teamId.HasValue
                ? new StatementTeam(teamId.Value, await GetTeamNameAsync(teamId.Value, ct), Member: null, [])
                : null;

            var statement = new Statement
            {
                Actor = actor,
                Verb = CreateVerb($"https://crucible.sei.cmu.edu/xapi/verbs/{action}", verbDisplay),
                Target = activity,
                Context = BuildContext(viewId, team)
            };

            await _queue.EnqueueAsync(new XApiQueuedStatementEntity
            {
                StatementJson = statement.ToJson(true),
                Verb = action,
                ActivityId = activity.Id,
                ViewId = viewId
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to queue xAPI user follow action {Action} for User {UserId}.", action, userId);
        }
    }

    private async Task EnqueueConsoleLifecycleAsync(
        Guid vmId,
        IEnumerable<Guid> activeTeamIds,
        string verbId,
        string verbDisplay,
        string verb,
        TimeSpan? duration,
        CancellationToken ct)
    {
        if (!IsConfigured(_options))
        {
            return;
        }

        var actor = CreateActor();
        if (actor is null)
        {
            _logger.LogWarning("Skipping xAPI console event because the authenticated user has no subject or issuer claim.");
            return;
        }

        var vm = await _context.Vms
            .Include(item => item.VmTeams)
            .SingleOrDefaultAsync(item => item.Id == vmId, ct);
        if (vm is null)
        {
            _logger.LogWarning("Skipping xAPI console event because VM {VmId} was not found.", vmId);
            return;
        }

        var activeTeamIdArray = activeTeamIds
            .Where(teamId => teamId != Guid.Empty)
            .Distinct()
            .ToArray();

        Guid viewId;
        StatementTeam team = null;

        if (activeTeamIdArray.Length > 0)
        {
            (viewId, team) = await ResolveActorTeamAsync(activeTeamIdArray, actor, ct);
        }
        else
        {
            viewId = (await GetViewIdsAsync(vm.VmTeams.Select(vmTeam => vmTeam.TeamId).ToArray(), ct)).FirstOrDefault();
        }

        var activity = BuildConsoleActivity(vm);

        var statement = new Statement
        {
            Actor = actor,
            Verb = CreateVerb(verbId, verbDisplay),
            Target = activity,
            Context = BuildContext(viewId, team)
        };

        if (duration.HasValue)
        {
            // Whole seconds: xAPI does not keep more than hundredths, and none of these are that exact.
            statement.Result = new Result { Duration = TimeSpan.FromSeconds(Math.Round(duration.Value.TotalSeconds)) };
        }

        await _queue.EnqueueAsync(new XApiQueuedStatementEntity
        {
            StatementJson = statement.ToJson(true),
            Verb = verb,
            ActivityId = activity.Id,
            ViewId = viewId == Guid.Empty ? null : viewId
        }, ct);
    }

    // The team named on context.team and the view on registration and contextActivities.parent have to
    // describe the same team, so they are resolved together. Player API returns no view for a team it
    // cannot find, and those teams are passed over here rather than silently shifting the view to one team
    // while context.team names another.
    private async Task<(Guid ViewId, StatementTeam Team)> ResolveActorTeamAsync(
        IReadOnlyList<Guid> activeTeamIds,
        Agent actor,
        CancellationToken ct)
    {
        foreach (var teamId in activeTeamIds)
        {
            var teamInfo = await GetTeamInfoAsync(teamId, ct);

            if (teamInfo?.ViewId is not null)
            {
                return (teamInfo.ViewId.Value, new StatementTeam(teamId, teamInfo.TeamName, actor, activeTeamIds));
            }
        }

        // No team resolved to a view, so there is nothing to register against. Name the first team anyway:
        // the actor was working as it whether or not Player API can place it.
        return (Guid.Empty, new StatementTeam(activeTeamIds[0], null, actor, activeTeamIds));
    }

    // The teams the actor is working as when they act on a Vm: their primary team in each of the Vm's views
    // where they can see one of the Vm's teams. VmHub.SetActiveVirtualMachine applies the same rule, so a
    // console session and the actions taken during it name the same team. The Vm's own teams are not used
    // directly, because the actor may be on none of them.
    private async Task<(Guid ViewId, StatementTeam Team)> ResolveVmActorTeamAsync(
        VmEntity vm,
        Agent actor,
        CancellationToken ct)
    {
        var vmTeamIds = vm.VmTeams.Select(vmTeam => vmTeam.TeamId).ToArray();
        var viewIds = await GetViewIdsAsync(vmTeamIds, ct);

        var actorTeams = await LookUpInPlayerAsync<(Guid ViewId, Guid TeamId)[]>(async token =>
        {
            var primaryTeams = new List<(Guid ViewId, Guid TeamId)>();

            foreach (var viewId in viewIds)
            {
                var visibility = await _playerService.GetVisibilityContextAsync(viewId, token);

                if (visibility.PrimaryTeamId.HasValue && vmTeamIds.Any(visibility.TeamIds.Contains))
                {
                    primaryTeams.Add((viewId, visibility.PrimaryTeamId.Value));
                }
            }

            return primaryTeams.ToArray();
        }, [], ct);

        if (actorTeams.Length == 0)
        {
            return (viewIds.FirstOrDefault(), null);
        }

        // The view is the one the team was found in, so a failure finding the team's name costs only the name.
        var (actorViewId, actorTeamId) = actorTeams[0];
        var teamName = await GetTeamNameAsync(actorTeamId, ct);
        return (actorViewId, new StatementTeam(actorTeamId, teamName, actor, actorTeams.Select(x => x.TeamId).ToArray()));
    }

    private Task<Guid[]> GetViewIdsAsync(Guid[] teamIds, CancellationToken ct) =>
        LookUpInPlayerAsync(token => _viewService.GetViewIdsForTeams(teamIds, token), [], ct);

    // One team per call: GetInfoForTeams carries no team id on its results and drops teams that share a
    // view, so a batch call cannot say which name belongs to which team. The results are cached.
    private Task<TeamInfo> GetTeamInfoAsync(Guid teamId, CancellationToken ct) =>
        LookUpInPlayerAsync(
            async token => (await _viewService.GetInfoForTeams([teamId], token)).FirstOrDefault(),
            null,
            ct);

    private async Task<string> GetTeamNameAsync(Guid teamId, CancellationToken ct) =>
        (await GetTeamInfoAsync(teamId, ct))?.TeamName;

    /// <summary>
    /// Asks Player API for something a statement is better with but does not need. A failure costs the
    /// statement that detail rather than the statement. After one timeout nothing more is asked for the rest
    /// of the request, so a bulk operation waits once rather than once per Vm.
    /// </summary>
    private async Task<T> LookUpInPlayerAsync<T>(
        Func<CancellationToken, Task<T>> lookUp,
        T fallback,
        CancellationToken ct)
    {
        if (_playerTimedOut)
        {
            return fallback;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(PlayerLookupTimeout);

        try
        {
            // Fetching a token for Player API blocks its thread and does not watch the timeout, so the wait is
            // ended here rather than left to the call. The abandoned call keeps its thread until it finishes.
            return await Task.Run(() => lookUp(timeout.Token), timeout.Token).WaitAsync(timeout.Token);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            _playerTimedOut = timeout.IsCancellationRequested;
            _logger.LogWarning(ex, "Could not look up team or view details in Player API for an xAPI statement.");
            return fallback;
        }
    }

    private Task TrackVmActionAsync(
        Guid vmId,
        string action,
        string verbDisplay,
        string activityName,
        IReadOnlyDictionary<string, string> actionExtensions,
        CancellationToken ct) =>
        TrackVmActionAsync(
            vmId,
            token => _context.Vms
                .Include(item => item.VmTeams)
                .SingleOrDefaultAsync(item => item.Id == vmId, token),
            action,
            verbDisplay,
            activityName,
            actionExtensions,
            hasConsole: true,
            ct);

    private async Task TrackVmActionAsync(
        Guid vmId,
        Func<CancellationToken, Task<VmEntity>> getVm,
        string action,
        string verbDisplay,
        string activityName,
        IReadOnlyDictionary<string, string> actionExtensions,
        bool hasConsole,
        CancellationToken ct)
    {
        try
        {
            if (!IsConfigured(_options))
            {
                return;
            }

            var actor = CreateActor();
            if (actor is null)
            {
                _logger.LogWarning(
                    "Skipping xAPI VM action {Action} because the authenticated user has no subject or issuer claim.",
                    action);
                return;
            }

            var vm = await getVm(ct);
            if (vm is null)
            {
                _logger.LogWarning("Skipping xAPI VM action {Action} because VM {VmId} was not found.", action, vmId);
                return;
            }

            var (viewId, team) = await ResolveVmActorTeamAsync(vm, actor, ct);
            var activity = BuildVmActionActivity(vm, action, activityName, hasConsole);
            var context = BuildContext(viewId, team);
            AddExtensions(context, actionExtensions);

            var statement = new Statement
            {
                Actor = actor,
                Verb = CreateVerb($"https://crucible.sei.cmu.edu/xapi/verbs/{action}", verbDisplay),
                Target = activity,
                Context = context
            };

            await _queue.EnqueueAsync(new XApiQueuedStatementEntity
            {
                StatementJson = statement.ToJson(true),
                Verb = action,
                ActivityId = activity.Id,
                ViewId = viewId == Guid.Empty ? null : viewId
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to queue xAPI VM action {Action} for VM {VmId}.", action, vmId);
        }
    }

    private async Task TrackViewIsoActionAsync(
        Guid viewId,
        string action,
        string verbDisplay,
        string scope,
        string filename,
        CancellationToken ct)
    {
        try
        {
            if (!IsConfigured(_options))
            {
                return;
            }

            var actor = CreateActor();
            if (actor is null)
            {
                _logger.LogWarning(
                    "Skipping xAPI ISO action {Action} because the authenticated user has no subject or issuer claim.",
                    action);
                return;
            }

            var name = new LanguageMap();
            name.Add("en-US", filename);

            var description = new LanguageMap();
            // The same for every action, because uploading and deleting a file name one activity.
            description.Add("en-US", "ISO file in a Player view.");

            var extensions = new JObject
            {
                ["https://crucible.sei.cmu.edu/xapi/extensions/iso-scope"] = scope
            };
            var activity = new Activity
            {
                Id = $"{_options.ApiUrl.TrimEnd('/')}/views/{viewId}/isos/{Uri.EscapeDataString(filename)}",
                Definition = new ActivityDefinition
                {
                    Type = new Uri("http://id.tincanapi.com/activitytype/file"),
                    Name = name,
                    Description = description,
                    MoreInfo = BuildMoreInfo(_options.VmUiUrl, $"/views/{viewId}"),
                    Extensions = new TinCan.Extensions(extensions)
                }
            };

            var primaryTeam = await LookUpInPlayerAsync(
                token => _playerService.GetPrimaryTeamByViewIdAsync(viewId, token), null, ct);
            var team = primaryTeam is null
                ? null
                : new StatementTeam(primaryTeam.Id, primaryTeam.Name, actor, []);

            var statement = new Statement
            {
                Actor = actor,
                Verb = CreateVerb($"https://crucible.sei.cmu.edu/xapi/verbs/{action}", verbDisplay),
                Target = activity,
                Context = BuildContext(viewId, team)
            };

            await _queue.EnqueueAsync(new XApiQueuedStatementEntity
            {
                StatementJson = statement.ToJson(true),
                Verb = action,
                ActivityId = activity.Id,
                ViewId = viewId
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to queue xAPI ISO action {Action} for View {ViewId}.", action, viewId);
        }
    }

    private Agent CreateActor()
    {
        var subject = _user?.FindFirst("sub")?.Value;
        var issuer = _options.IssuerUrl ?? _user?.FindFirst("iss")?.Value;
        if (string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(issuer))
        {
            return null;
        }

        if (!Uri.TryCreate(issuer, UriKind.Absolute, out var issuerUri))
        {
            return null;
        }

        return new Agent
        {
            Name = _user.FindFirst("name")?.Value ?? _user.Identity?.Name ?? "Unknown User",
            Account = new AgentAccount
            {
                HomePage = issuerUri,
                Name = subject
            }
        };
    }

    private Activity BuildConsoleActivity(VmEntity vm)
    {
        var extensions = BuildVmExtensions(vm);

        var name = new LanguageMap();
        name.Add("en-US", $"{vm.Name ?? vm.Id.ToString()} Console");

        var description = new LanguageMap();
        description.Add("en-US", "Virtual machine console.");

        return new Activity
        {
            Id = $"{_options.ApiUrl.TrimEnd('/')}/vms/{vm.Id}/console",
            Definition = new ActivityDefinition
            {
                Type = new Uri("http://activitystrea.ms/schema/1.0/application"),
                Name = name,
                Description = description,
                MoreInfo = BuildVmConsoleMoreInfo(vm),
                Extensions = new TinCan.Extensions(extensions)
            }
        };
    }

    private Activity BuildVmActionActivity(
        VmEntity vm,
        string action,
        string activityName,
        bool hasConsole)
    {
        var extensions = BuildVmExtensions(vm);

        var name = new LanguageMap();
        name.Add("en-US", $"{vm.Name ?? vm.Id.ToString()} {activityName}");

        var description = new LanguageMap();
        description.Add("en-US", $"Virtual machine {activityName} action was accepted by Player VM API.");

        return new Activity
        {
            Id = $"{_options.ApiUrl.TrimEnd('/')}/vms/{vm.Id}/actions/{action}",
            Definition = new ActivityDefinition
            {
                Type = new Uri("http://adlnet.gov/expapi/activities/simulation"),
                Name = name,
                Description = description,
                MoreInfo = hasConsole ? BuildVmConsoleMoreInfo(vm) : null,
                Extensions = new TinCan.Extensions(extensions)
            }
        };
    }

    // The address users are given for this Vm, which may be its own or one set for its type, with ConsoleUiUrl
    // standing in for the default. Leaving ConsoleUiUrl unset leaves the link out for every Vm.
    private Uri BuildVmConsoleMoreInfo(VmEntity vm)
    {
        if (!TryGetWebUrl(_options.ConsoleUiUrl, out _))
        {
            return null;
        }

        var url = vm.GetUrl(new ConsoleUrlOptions
        {
            DefaultUrl = _options.ConsoleUiUrl,
            Vsphere = _consoleUrls.Vsphere,
            Proxmox = _consoleUrls.Proxmox,
            Guacamole = _consoleUrls.Guacamole
        });

        return TryGetWebUrl(url, out var consoleUrl) ? consoleUrl : null;
    }

    // An LRS keeps these links permanently, so an unset or relative UI url leaves the link out rather than
    // recording one that opens nothing.
    private static Uri BuildMoreInfo(string uiUrl, string path) =>
        TryGetWebUrl(uiUrl, out _) ? new Uri(uiUrl.TrimEnd('/') + path) : null;

    // The scheme is checked because "/some/path" is an absolute file URL on Linux.
    private static bool TryGetWebUrl(string value, out Uri url) =>
        Uri.TryCreate(value, UriKind.Absolute, out url) &&
        (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);

    private static JObject BuildVmExtensions(VmEntity vm)
    {
        var extensions = new JObject
        {
            ["https://crucible.sei.cmu.edu/xapi/extensions/vm-id"] = vm.Id.ToString(),
            ["https://crucible.sei.cmu.edu/xapi/extensions/vm-type"] = vm.Type.ToString(),
            ["https://crucible.sei.cmu.edu/xapi/extensions/team-ids"] =
                // The teams the Vm is shared with, the same for every actor. Sorted because this is part of the
                // activity definition, which should not vary with the order the database returned the rows.
                string.Join(",", vm.VmTeams.Select(team => team.TeamId).Order())
        };

        if (!string.IsNullOrWhiteSpace(vm.Name))
        {
            extensions["https://crucible.sei.cmu.edu/xapi/extensions/vm-name"] = vm.Name;
        }

        if (vm.IpAddresses?.Length > 0)
        {
            extensions["https://crucible.sei.cmu.edu/xapi/extensions/vm-ip-addresses"] =
                string.Join(",", vm.IpAddresses);
        }

        return extensions;
    }

    private Context BuildContext(Guid viewId, StatementTeam team)
    {
        var context = new Context
        {
            Platform = _options.Platform,
            Language = "en-US",
            ContextActivities = new ContextActivities
            {
                Category =
                [
                    new Activity { Id = ProfileActivityId }
                ]
            }
        };

        if (viewId != Guid.Empty)
        {
            context.Registration = viewId;
            context.ContextActivities.Parent =
            [
                new Activity
                {
                    Id = $"{_options.PlayerApiUrl.TrimEnd('/')}/views/{viewId}",
                    Definition = new ActivityDefinition
                    {
                        Type = new Uri("http://adlnet.gov/expapi/activities/simulation")
                    }
                }
            ];
        }

        AddTeam(context, team);

        return context;
    }

    // Which snapshot, ISO or network an action used differs from one statement to the next, while the action's
    // activity is the same one each time, so it goes on the statement for the reason given on AddTeam.
    private static void AddExtensions(Context context, IReadOnlyDictionary<string, string> extensions)
    {
        var values = new JObject();
        foreach (var extension in extensions.Where(item => !string.IsNullOrWhiteSpace(item.Value)))
        {
            values[$"https://crucible.sei.cmu.edu/xapi/extensions/{extension.Key}"] = extension.Value;
        }

        if (values.HasValues)
        {
            context.Extensions = new TinCan.Extensions(values);
        }
    }

    // The actor's team belongs on the statement rather than on the activity definition. The console
    // activity id is the same for every user of a Vm, and an LRS may keep the definition it received most
    // recently, so per actor data written there is whatever the last participant sent.
    private void AddTeam(Context context, StatementTeam team)
    {
        if (team is null || !TryGetTeamHomePage(_options, out var homePage))
        {
            return;
        }

        context.Team = new Group
        {
            Name = team.Name,
            Account = new AgentAccount
            {
                HomePage = homePage,
                Name = team.Id.ToString()
            },
            Member = team.Member is null ? [] : [team.Member]
        };

        // A user can be active on more than one team when the Vm is shared across views they belong to.
        // context.team can only name one of them, so the full set goes in "other".
        if (team.ActiveTeamIds.Count > 1)
        {
            context.ContextActivities.Other = team.ActiveTeamIds
                .Select(teamId => new Activity
                {
                    Id = $"{_options.PlayerApiUrl.TrimEnd('/')}/teams/{teamId}"
                })
                .ToList();
        }
    }

    /// <summary>
    /// The home page of a team's account. It has to be the value Player API sends, or the LRS holds one team
    /// as two accounts and team rollups split between the two applications. Callers that run per statement
    /// stay quiet when it is missing; <see cref="XApiBackgroundService"/> reports it once instead.
    /// </summary>
    public static bool TryGetTeamHomePage(XApiOptions options, out Uri homePage) =>
        TryGetWebUrl(options.PlayerUiUrl, out homePage);

    /// <summary>The team a statement names on context.team.</summary>
    /// <param name="Id">The team's id in Player.</param>
    /// <param name="Name">Null when Player API could not be asked.</param>
    /// <param name="Member">The actor when they are on the team; null when the team is someone else's.</param>
    /// <param name="ActiveTeamIds">Every team the actor is working as, when that is more than this one.</param>
    private sealed record StatementTeam(Guid Id, string Name, Agent Member, IReadOnlyCollection<Guid> ActiveTeamIds);

    private static Verb CreateVerb(string id, string display)
    {
        var languageMap = new LanguageMap();
        languageMap.Add("en-US", display);

        return new Verb
        {
            Id = new Uri(id),
            Display = languageMap
        };
    }
}
