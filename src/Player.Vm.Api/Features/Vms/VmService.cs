// Copyright 2022 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using Microsoft.EntityFrameworkCore;
using Npgsql;
using Player.Vm.Api.Data;
using Player.Vm.Api.Domain.Services;
using Player.Vm.Api.Infrastructure.Authorization;
using Player.Vm.Api.Infrastructure.Exceptions;
using Player.Vm.Api.Infrastructure.Extensions;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Security.Principal;
using System.Threading;
using System.Threading.Tasks;
using Player.Vm.Api.Features.Networks;
using Player.Vm.Api.Infrastructure.Options;

namespace Player.Vm.Api.Features.Vms
{
    public interface IVmService
    {

        Task<Vm[]> GetAllAsync(CancellationToken ct);
        Task<Vm> GetAsync(Guid id, CancellationToken ct);
        Task<Vm> GetRecordAsync(Guid id, CancellationToken ct);
        Task<IEnumerable<Vm>> GetByTeamIdAsync(Guid teamId, string name, bool includePersonal, bool onlyMine, CancellationToken ct);
        Task<IEnumerable<Vm>> GetByViewIdAsync(Guid viewId, string name, bool includePersonal, bool onlyMine, CancellationToken ct);
        Task<IEnumerable<Vm>> GetAllByViewIdAsync(Guid viewId, CancellationToken ct);
        Task<Vm> CreateAsync(VmCreateForm form, CancellationToken ct);
        Task<Vm> UpdateAsync(Guid id, VmUpdateForm form, CancellationToken ct);
        Task<bool> DeleteAsync(Guid id, CancellationToken ct);
        Task<bool> AddToTeamAsync(Guid vmId, Guid teamId, CancellationToken ct);
        Task<bool> RemoveFromTeamAsync(Guid vmId, Guid teamId, CancellationToken ct);
        Task<VmMap> CreateMapAsync(VmMapCreateForm form, Guid viewId, CancellationToken ct);
        Task<VmMap[]> GetAllMapsAsync(CancellationToken ct);
        Task<VmMap> GetMapAsync(Guid mapId, CancellationToken ct);
        Task<VmMap> GetTeamMapAsync(Guid teamId, CancellationToken ct);
        Task<bool> DeleteMapAsync(Guid mapId, CancellationToken ct);
        Task<VmMap> UpdateMapAsync(VmMapUpdateForm form, Guid mapId, CancellationToken ct);
        Task<VmMap[]> GetViewMapsAsync(Guid viewId, CancellationToken ct);
        Task<VmMap[]> GetAllViewMapsAsync(Guid viewId, CancellationToken ct);
        Task<SimpleTeam[]> GetTeamsAsync(Guid viewId, CancellationToken ct);
        Task<bool> CanAccessVm(Domain.Models.Vm vm, CancellationToken ct);
        Task<EffectiveNetworkPermission> GetEffectiveNetworkPermissions(
            Guid viewId, IEnumerable<Guid> vmTeamIds,
            Domain.Models.VmType providerType, string providerInstanceId,
            CancellationToken ct);
    }

    public class VmService : IVmService
    {
        private readonly VmContext _context;
        private readonly IPlayerService _playerService;
        private readonly IViewService _viewService;
        private readonly ClaimsPrincipal _user;
        private readonly ConsoleUrlOptions _consoleUrls;
        private readonly INetworkService _networkService;
        private readonly IXApiService _xApiService;

        public VmService(
            VmContext context,
            IPlayerService playerService,
            IViewService viewService,
            IPrincipal user,
            ConsoleUrlOptions consoleUrls,
            INetworkService networkService,
            IXApiService xApiService)
        {
            _context = context;
            _playerService = playerService;
            _viewService = viewService;
            _user = user as ClaimsPrincipal;
            _consoleUrls = consoleUrls;
            _networkService = networkService;
            _xApiService = xApiService;
        }

        public async Task<Vm[]> GetAllAsync(CancellationToken ct)
        {
            // With no teams or Views to check, only a system-level Vm permission can pass.
            if (!await _playerService.CanViewVms([], [], ct))
                throw new ForbiddenException();

            var vms = await _context.Vms
                .Include(x => x.VmTeams)
                .ToArrayAsync(ct);

            return vms.Select(x => x.ToVm(_consoleUrls)).ToArray();
        }

        public async Task<Vm> GetAsync(Guid id, CancellationToken ct)
        {
            var vmEntity = await _context.Vms
                .Include(v => v.VmTeams)
                .Where(v => v.Id == id)
                .SingleOrDefaultAsync(ct);

            await CanAccessVm(vmEntity, ct);
            var model = vmEntity.ToVm(_consoleUrls);
            return model;
        }

        /// <summary>
        /// The Vm for GET vms/{id}. A caller who may update or delete the Vm (manage on every one of its
        /// teams) may also read it back, so an automation account that creates Vms with a manage permission
        /// (Caster's Terraform provider) can confirm what it wrote. This is only the record: consoles, power
        /// and the other Vm operations still go through <see cref="GetAsync"/> and need a Vm permission.
        /// </summary>
        public async Task<Vm> GetRecordAsync(Guid id, CancellationToken ct)
        {
            var vmEntity = await _context.Vms
                .Include(v => v.VmTeams)
                .Where(v => v.Id == id)
                .SingleOrDefaultAsync(ct);

            if (vmEntity == null)
                throw new EntityNotFoundException<Vm>();

            // The global grants are answered before any scoped lookup, which can fail on its own (a team
            // whose View is gone from Player): ManageViews here, a global Vm permission inside CanAccessVm.
            // The scoped manage permission is the fallback for a caller the Vm permission refused, or whose
            // Vm permission check hit a team whose View Player no longer has; the fallback skips that team.
            if (await _playerService.CanManageTeams([], ct))
                return vmEntity.ToVm(_consoleUrls);

            try
            {
                await CanAccessVm(vmEntity, ct);
            }
            catch (Exception ex) when (ex is ForbiddenException or Player.Api.Client.ApiException { StatusCode: 404 })
            {
                if (!await CanManageEveryTeam(vmEntity.VmTeams.Select(v => v.TeamId), skipGoneTeams: true, ct))
                    throw;
            }

            return vmEntity.ToVm(_consoleUrls);
        }

        /// <summary>
        /// Whether the caller manages every one of these teams, the rule for creating, updating, deleting
        /// and reading back a Vm. <see cref="IPlayerService.CanManageTeams"/> passes on any one of them,
        /// which would let a manager of one team change a Vm another team shares. ManageViews always passes;
        /// otherwise no teams is a refusal.
        /// </summary>
        /// <remarks>
        /// With <c>skipGoneTeams</c>, a team Player no longer has is skipped rather than refused, as long as
        /// one team is left. Vm.Api keeps a Vm's link to a team deleted in Player, which would otherwise lock
        /// every scoped manager out of the Vm. Creating passes false, so a new Vm is not put on a team Player
        /// doesn't have.
        /// </remarks>
        private async Task<bool> CanManageEveryTeam(IEnumerable<Guid> teamIds, bool skipGoneTeams, CancellationToken ct)
        {
            if (await _playerService.CanManageTeams([], ct))
                return true;

            var results = await Task.WhenAll(teamIds.Distinct().Select(teamId => CanManageTeam(teamId, ct)));
            var counted = skipGoneTeams ? results.Where(x => x.HasValue).ToArray() : results;

            return counted.Length > 0 && counted.All(x => x == true);
        }

        /// <summary>Whether the caller manages one of these teams, skipping any team Player no longer has.</summary>
        private async Task<bool> CanManageAnyTeam(IEnumerable<Guid> teamIds, CancellationToken ct)
        {
            if (await _playerService.CanManageTeams([], ct))
                return true;

            var results = await Task.WhenAll(teamIds.Distinct().Select(teamId => CanManageTeam(teamId, ct)));

            return results.Any(x => x == true);
        }

        /// <summary>Whether the caller manages this team, or null for a team Player no longer has.</summary>
        private async Task<bool?> CanManageTeam(Guid teamId, CancellationToken ct)
        {
            if (await _viewService.GetViewIdForTeam(teamId, ct) == null)
                return null;

            try
            {
                return await _playerService.CanManageTeams([teamId], ct);
            }
            catch (Player.Api.Client.ApiException ex) when (ex.StatusCode == 404)
            {
                // The team's View was deleted in Player while the team is still in ViewService's cache:
                // Player 404s the caller's teams in that View.
                return null;
            }
        }

        public async Task<bool> CanAccessVm(Domain.Models.Vm vm, CancellationToken ct)
        {
            if (vm == null)
                throw new EntityNotFoundException<Vm>();

            var teamIds = vm.VmTeams.Select(x => x.TeamId);

            if (!await _playerService.CanViewVms(teamIds, null, ct))
                throw new ForbiddenException();

            // Someone else's personal Vm is only reachable with a Vm permission that reaches beyond a
            // single team - a team-scoped grant covers the team's shared Vms, not its members' own.
            if (vm.UserId.HasValue && vm.UserId != _user.GetId() &&
                !await _playerService.Can(
                    teamIds,
                    [],
                    AppPermissions.VmReadSystem,
                    AppPermissions.VmReadView,
                    [],
                    ct))
                throw new ForbiddenException("This machine belongs to another user");

            return true;
        }

        public async Task<IEnumerable<Vm>> GetByTeamIdAsync(Guid teamId, string name, bool includePersonal, bool onlyMine, CancellationToken ct)
        {
            var visibility = await _playerService.GetVisibilityContextForTeamAsync(teamId, ct);
            if (!visibility.TeamIds.Contains(teamId))
                throw new ForbiddenException();

            // Seeing a team is not the same as seeing its Vms; the caller needs a Vm permission too.
            if (!await _playerService.CanViewVms([teamId], null, ct))
                throw new ForbiddenException();

            IQueryable<Domain.Models.Vm> vmQuery = _context.VmTeams
                .Where(v => v.TeamId == teamId)
                .Select(v => v.Vm)
                .Distinct()
                .Include(v => v.VmTeams);

            if (onlyMine)
            {
                vmQuery = vmQuery.Where(v => v.UserId.HasValue && v.UserId == _user.GetId());
            }
            else if (!includePersonal)
            {
                vmQuery = vmQuery.Where(v => !v.UserId.HasValue);
            }

            if (!string.IsNullOrEmpty(name))
                vmQuery = vmQuery.Where(v => v.Name == name);

            // order the vms by name honoring trailing number as a number (i.e. abc1, abc2, abc10, abc11)
            var vmList = sortVmsByNumber(await vmQuery.ToListAsync(ct));

            if (includePersonal && !onlyMine)
            {
                var personalVms = vmList.Where(v => v.UserId.HasValue).ToList();

                if (personalVms.Any())
                {
                    if (!visibility.CanViewAllTeams)
                    {
                        foreach (var userVm in personalVms)
                        {
                            if (userVm.UserId.Value != _user.GetId())
                            {
                                vmList.Remove(userVm);
                            }
                        }
                    }
                }
            }

            return MapVisibleCollection(vmList, visibility.TeamIds);
        }

        public async Task<IEnumerable<Vm>> GetByViewIdAsync(Guid viewId, string name, bool includePersonal, bool onlyMine, CancellationToken ct)
        {
            List<Domain.Models.Vm> vmList = new List<Domain.Models.Vm>();
            var visibility = await _playerService.GetVisibilityContextAsync(viewId, ct);
            var teams = await _playerService.GetTeamsByViewIdAsync(viewId, ct);
            if (teams == null)
                return [];

            // Only the visible teams whose Vms the caller may also see.
            var vmVisibleTeamIds = await _playerService.GetTeamIdsWithPermissionAsync(
                viewId,
                visibility.TeamIds,
                AppPermissions.VmReadSystem,
                AppPermissions.VmReadView,
                AppPermissions.VmReadTeam,
                ct);

            var teamIds = teams.Select(t => t.Id).Where(vmVisibleTeamIds.Contains).ToArray();

            if (onlyMine)
            {
                var vmQuery = _context.VmTeams
                    .Include(v => v.Vm)
                    .ThenInclude(v => v.VmTeams)
                    .Where(v => teamIds.Contains(v.TeamId))
                    .Where(v => v.Vm.UserId.HasValue && v.Vm.UserId == _user.GetId());

                var vmTeams = await vmQuery.ToListAsync(ct);
                vmList = vmTeams.Select(v => v.Vm).Distinct().ToList();

                if (vmList.Count > 1)
                {
                    // Order by vm on user's primary team, since workstation app only looks at first result currently
                    var primaryTeam = teams.FirstOrDefault(t => t.IsPrimary);

                    if (primaryTeam != null)
                    {
                        vmList = vmList.OrderByDescending(v => v.VmTeams.Select(x => x.TeamId).Contains(primaryTeam.Id)).ToList();
                    }
                }
            }
            else
            {
                // We need to include team ids because sorting by team ids in front end requires having the team ids
                var vmQuery = _context.Vms
                    .Include(v => v.VmTeams)
                    .Where(v => v.VmTeams.Any(vt => teamIds.Contains(vt.TeamId)))
                    .Distinct();

                if (!includePersonal)
                {
                    vmQuery = vmQuery.Where(v => !v.UserId.HasValue);
                }

                if (!string.IsNullOrEmpty(name))
                    vmQuery = vmQuery.Where(v => v.Name == name);

                // order the vms by name honoring trailing number as a number (i.e. abc1, abc2, abc10, abc11)
                vmList = sortVmsByNumber(await vmQuery.ToListAsync(ct));

                if (includePersonal && !onlyMine)
                {
                    var personalVms = vmList.Where(v => v.UserId.HasValue).ToList();

                    foreach (var userVm in personalVms)
                    {
                        if (userVm.UserId.Value != _user.GetId() &&
                            !visibility.CanViewAllTeams)
                        {
                            vmList.Remove(userVm);
                        }
                    }
                }
            }

            // Team labels follow team visibility - a shared Vm names every team the caller can see,
            // including ones on which it holds no Vm permission.
            return MapVisibleCollection(vmList, visibility.TeamIds);
        }

        /// <summary>
        /// Every Vm in the View, personal ones included, whether or not the caller is on any of its
        /// teams. For callers whose access comes from a system- or View-level Vm permission rather than
        /// from membership - an administrator, or a service account such as Steamfitter's, which runs
        /// tasks against a View it was never added to. Null for a View player.api does not have.
        /// </summary>
        public async Task<IEnumerable<Vm>> GetAllByViewIdAsync(Guid viewId, CancellationToken ct)
        {
            if (!await _playerService.CanViewVms([], [viewId], ct))
                throw new ForbiddenException();

            var teamIds = (await _viewService.GetTeamsForView(viewId, bypassCache: true, ct))?.ToArray();

            if (teamIds == null)
                return null;

            var vms = await _context.Vms
                .Include(v => v.VmTeams)
                .Where(v => v.VmTeams.Any(vt => teamIds.Contains(vt.TeamId)))
                .ToListAsync(ct);

            // A Vm shared into another View keeps that View's teams off the result: the permission
            // checked above says nothing about them.
            return MapVisibleCollection(sortVmsByNumber(vms), teamIds.ToHashSet());
        }

        private IEnumerable<Vm> MapVisibleCollection(
            IEnumerable<Domain.Models.Vm> vmEntities,
            IReadOnlySet<Guid> visibleTeamIds)
        {
            var models = vmEntities.Select(x => x.ToVm(_consoleUrls)).ToArray();

            foreach (var model in models)
            {
                model.TeamIds = (model.TeamIds ?? [])
                    .Where(visibleTeamIds.Contains)
                    .ToArray();
            }

            return models;
        }

        public async Task<Vm> CreateAsync(VmCreateForm form, CancellationToken ct)
        {
            if (_context.Vms.Where(v => v.Id == form.Id).Any())
            {
                throw new ForbiddenException("Vm already exists");
            }

            var vmEntity = form.ToEntity();
            var formTeams = vmEntity.VmTeams.Select(v => v.TeamId).Distinct();

            if (!formTeams.Any())
                throw new ForbiddenException("Must include at least 1 team");

            if (!await CanManageEveryTeam(formTeams, skipGoneTeams: false, ct))
                throw new ForbiddenException();

            await EnsureProxmoxVmCanBeRegistered(form.ProxmoxVmInfo, ct);

            _context.Vms.Add(vmEntity);
            await SaveRegisteringProxmoxVm(form.ProxmoxVmInfo, ct);
            await _xApiService.TrackVmCreatedAsync(vmEntity, CancellationToken.None);

            return vmEntity.ToVm(_consoleUrls);
        }

        // Proxmox reserves vmids below 100 for itself and allocates none above 999999999.
        private const int MinProxmoxVmId = 100;
        private const int MaxProxmoxVmId = 999_999_999;

        /// <summary>
        /// A Proxmox VM can back only one Player VM, because its vmid is the key of the ProxmoxVmInfo
        /// table. The vmid must also be one Proxmox could have assigned: the key is an identity column, so
        /// a 0 would otherwise be replaced by a number the database picked. The owning VM isn't named,
        /// because it may belong to a team the caller can't see.
        /// </summary>
        private async Task EnsureProxmoxVmCanBeRegistered(ProxmoxVmInfo info, CancellationToken ct)
        {
            if (info == null)
                return;

            if (info.Id < MinProxmoxVmId || info.Id > MaxProxmoxVmId)
                throw new BadRequestException(
                    $"Proxmox VM ids range from {MinProxmoxVmId} to {MaxProxmoxVmId}; {info.Id} is outside that range.");

            if (await _context.ProxmoxVmInfo.AnyAsync(p => p.Id == info.Id, ct))
                throw ProxmoxVmAlreadyRegistered(info.Id);
        }

        /// <summary>
        /// Saves, turning a duplicate vmid into the same 409 <see cref="EnsureProxmoxVmCanBeRegistered"/>
        /// gives. The check can't see a registration that another request commits after it runs.
        /// </summary>
        private async Task SaveRegisteringProxmoxVm(ProxmoxVmInfo info, CancellationToken ct)
        {
            try
            {
                await _context.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (info != null && ex.GetBaseException() is PostgresException
            {
                SqlState: PostgresErrorCodes.UniqueViolation,
                ConstraintName: "PK_proxmox_vm_info"
            })
            {
                throw ProxmoxVmAlreadyRegistered(info.Id);
            }
        }

        private static ConflictException ProxmoxVmAlreadyRegistered(int vmid) =>
            new($"Proxmox VM {vmid} is already registered to another virtual machine.");

        /// <summary>
        /// The vmid is the key of the VM's ProxmoxVmInfo row, so EF can't change it in place. Pointing the
        /// VM at another vmid replaces the row instead, and keeping the vmid edits the existing one.
        /// </summary>
        private void UpdateProxmoxVmInfo(Domain.Models.Vm vmEntity, ProxmoxVmInfo info)
        {
            var current = vmEntity.ProxmoxVmInfo;

            if (info != null && current?.Id == info.Id)
            {
                current.Node = info.Node;
                current.Type = info.Type;
                return;
            }

            if (current != null)
                _context.ProxmoxVmInfo.Remove(current);

            vmEntity.ProxmoxVmInfo = null;

            if (info == null)
                return;

            // Added explicitly: EF would track a new row whose key is already set as Modified, and the
            // save would then update a row that doesn't exist.
            var replacement = new Domain.Models.ProxmoxVmInfo
            {
                Id = info.Id,
                VmId = vmEntity.Id,
                Node = info.Node,
                Type = info.Type
            };
            _context.ProxmoxVmInfo.Add(replacement);
            vmEntity.ProxmoxVmInfo = replacement;
        }

        public async Task<Vm> UpdateAsync(Guid id, VmUpdateForm form, CancellationToken ct)
        {
            // The teams are what the manage permission is checked against; without them only ManageViews passes.
            var vmEntity = await _context.Vms
                .Include(v => v.VmTeams)
                .Where(v => v.Id == id)
                .SingleOrDefaultAsync(ct);

            if (vmEntity == null)
                throw new EntityNotFoundException<Vm>();

            if (!await CanManageEveryTeam(vmEntity.VmTeams.Select(v => v.TeamId), skipGoneTeams: true, ct))
                throw new ForbiddenException();

            // Only a vmid the VM doesn't already have needs checking: resending its own is the usual edit.
            var registering = form.ProxmoxVmInfo != null && form.ProxmoxVmInfo.Id != vmEntity.ProxmoxVmInfo?.Id
                ? form.ProxmoxVmInfo
                : null;

            await EnsureProxmoxVmCanBeRegistered(registering, ct);

            form.ApplyTo(vmEntity);

            _context.Vms.Update(vmEntity);
            UpdateProxmoxVmInfo(vmEntity, form.ProxmoxVmInfo);
            await SaveRegisteringProxmoxVm(registering, ct);

            return vmEntity.ToVm(_consoleUrls);
        }

        public async Task<bool> DeleteAsync(Guid id, CancellationToken ct)
        {
            var vmEntity = await _context.Vms
                .Include(v => v.VmTeams)
                .Where(v => v.Id == id)
                .SingleOrDefaultAsync(ct);

            if (vmEntity == null)
                throw new EntityNotFoundException<Vm>();

            if (!await CanManageEveryTeam(vmEntity.VmTeams.Select(v => v.TeamId), skipGoneTeams: true, ct))
                throw new ForbiddenException();

            _context.Vms.Remove(vmEntity);
            await _context.SaveChangesAsync(ct);
            await _xApiService.TrackVmDeletedAsync(vmEntity, CancellationToken.None);

            return true;
        }

        public async Task<bool> AddToTeamAsync(Guid vmId, Guid teamId, CancellationToken ct)
        {
            var vm = await _context.Vms.SingleOrDefaultAsync(v => v.Id == vmId, ct);

            if (vm == null)
                throw new EntityNotFoundException<Vm>();

            if (!await _playerService.CanManageTeams([teamId], ct))
                throw new ForbiddenException();

            // Managing the team it joins is not enough: the caller must also manage a team the Vm is
            // already on, or a manager could take any Vm whose id they know onto their own team.
            var currentTeamIds = await _context.VmTeams
                .Where(vt => vt.VmId == vmId)
                .Select(vt => vt.TeamId)
                .ToListAsync(ct);

            if (!await CanManageAnyTeam(currentTeamIds, ct))
                throw new ForbiddenException();

            var vmteam = await _context.VmTeams.SingleOrDefaultAsync(vt => vt.VmId == vmId && vt.TeamId == teamId);

            if (vmteam != null)
                return true;

            Domain.Models.VmTeam entity = new Domain.Models.VmTeam { VmId = vmId, TeamId = teamId };
            _context.VmTeams.Add(entity);
            await _context.SaveChangesAsync(ct);

            return true;
        }

        public async Task<bool> RemoveFromTeamAsync(Guid vmId, Guid teamId, CancellationToken ct)
        {
            if (!await _playerService.CanManageTeams([teamId], ct))
                throw new ForbiddenException();

            var vmteam = await _context.VmTeams.SingleOrDefaultAsync(vt => vt.VmId == vmId && vt.TeamId == teamId);
            var numTeams = await _context.VmTeams.Where(vt => vt.VmId == vmId).CountAsync();

            if (vmteam == null)
                return true;

            if (numTeams == 1)
                throw new ForbiddenException("Vm must be on at least one team");

            _context.VmTeams.Remove(vmteam);
            await _context.SaveChangesAsync(ct);

            return true;
        }

        public async Task<VmMap> CreateMapAsync(VmMapCreateForm form, Guid viewId, CancellationToken ct)
        {
            try
            {
                await validateViewAndTeams(form.TeamIds, viewId, ct);

            }
            catch (Exception ex)
            {
                throw new ForbiddenException(ex.Message);
            }

            // Check if the team already has a map.
            var existing = await _context.Maps
                .ToListAsync(ct);

            var mapEntity = form.ToEntity();
            mapEntity.ViewId = viewId;

            _context.Maps.Add(mapEntity);
            await _context.SaveChangesAsync(ct);

            return mapEntity.ToVmMap();
        }

        public async Task<VmMap[]> GetAllMapsAsync(CancellationToken ct)
        {
            // With no teams or Views to check, only a system-level Map permission can pass.
            if (!await _playerService.CanViewMaps([], [], ct))
                throw new ForbiddenException();

            var maps = await _context.Maps
                .Include(x => x.Coordinates)
                .ToArrayAsync(ct);

            return maps.Select(x => x.ToVmMap()).ToArray();
        }

        public async Task<VmMap[]> GetViewMapsAsync(Guid viewId, CancellationToken ct)
        {
            var maps = await _context.Maps
                .Include(m => m.Coordinates)
                .Where(m => m.ViewId == viewId)
                .ToArrayAsync(ct);

            if (maps == null)
                return null;

            // This call is the View-existence probe, not a source of team data - the accessible-map
            // filter below asks the permission checks directly. A null result means the View is absent
            // from Player API, which must surface as 404 rather than an empty map list. Do not remove.
            var teams = await _playerService.GetTeamsByViewIdAsync(viewId, ct);

            if (teams == null)
                return null;

            var mapVisibleTeamIds = await _playerService.GetTeamIdsWithPermissionAsync(
                viewId,
                maps.SelectMany(m => m.TeamIds),
                AppPermissions.MapReadSystem,
                AppPermissions.MapReadView,
                AppPermissions.MapReadTeam,
                ct);

            // A teamless Map takes a View- or system-level Map permission - see CanViewMapAsync.
            var canViewTeamlessMaps = maps.Any(m => m.TeamIds.Count == 0) &&
                await _playerService.CanViewMaps([], [viewId], ct);

            var visibleMaps = maps.Where(m => m.TeamIds.Count == 0
                ? canViewTeamlessMaps
                : m.TeamIds.Any(mapVisibleTeamIds.Contains));

            return visibleMaps.Select(x => x.ToVmMap()).ToArray();
        }

        /// <summary>
        /// Every Map in the View, for a caller with a system- or View-level Map permission - the Map
        /// counterpart of <see cref="GetAllByViewIdAsync"/>. Null for a View player.api does not have.
        /// </summary>
        public async Task<VmMap[]> GetAllViewMapsAsync(Guid viewId, CancellationToken ct)
        {
            if (!await _playerService.CanViewMaps([], [viewId], ct))
                throw new ForbiddenException();

            // Maps are stored against their View id, so the roster is only the existence probe - an
            // unknown View must be a 404, not an empty list.
            if (await _viewService.GetTeamsForView(viewId, bypassCache: true, ct) == null)
                return null;

            var maps = await _context.Maps
                .Include(m => m.Coordinates)
                .Where(m => m.ViewId == viewId)
                .ToArrayAsync(ct);

            return maps.Select(x => x.ToVmMap()).ToArray();
        }

        public async Task<VmMap> GetMapAsync(Guid mapId, CancellationToken ct)
        {
            var vmMap = await _context.Maps
                .Include(m => m.Coordinates)
                .Where(m => m.Id == mapId)
                .SingleOrDefaultAsync(ct);

            if (vmMap == null)
                return null;

            if (!await CanViewMapAsync(vmMap, ct))
                throw new ForbiddenException("You do not have access to this map");

            return vmMap.ToVmMap();
        }

        /// <summary>
        /// A Map assigned to teams is readable with a Map permission on one of them, or at the View or
        /// system level. A Map assigned to no teams belongs to the View as a whole: with no teams to ask
        /// about, only a View- or system-level Map permission reads it.
        /// </summary>
        private async Task<bool> CanViewMapAsync(Domain.Models.VmMap map, CancellationToken ct) =>
            await _playerService.CanViewMaps(map.TeamIds, [map.ViewId], ct);

        public async Task<VmMap> GetTeamMapAsync(Guid teamId, CancellationToken ct)
        {
            if (!await _playerService.CanViewMaps([teamId], null, ct))
                throw new ForbiddenException();

            var maps = await _context.Maps
                .Include(m => m.Coordinates)
                .ToListAsync();

            foreach (Domain.Models.VmMap m in maps)
            {
                if (m.TeamIds.Contains(teamId))
                    return m.ToVmMap();
            }
            return null;
        }

        public async Task<VmMap> UpdateMapAsync(VmMapUpdateForm form, Guid mapId, CancellationToken ct)
        {
            var vmMapEntity = await _context.Maps
                .Where(m => m.Id == mapId)
                .Include(m => m.Coordinates)
                .SingleOrDefaultAsync(ct);

            if (vmMapEntity == null)
                throw new EntityNotFoundException<VmMap>();

            // The caller must be able to manage the Map as it stands as well as the Map it will become,
            // so that a Map cannot be moved off teams the caller has no say over.
            if (!await CanManageMapsForTeamsAsync(vmMapEntity.TeamIds, vmMapEntity.ViewId, ct))
                throw new ForbiddenException();

            try
            {
                await validateViewAndTeams(form.TeamIds, vmMapEntity.ViewId, ct);
            }
            catch (Exception ex)
            {
                throw new ForbiddenException(ex.Message);
            }

            vmMapEntity.Coordinates.Clear();
            foreach (var coord in form.Coordinates)
            {
                var tempCoord = coord.ToEntity();
                tempCoord.Id = Guid.Empty;

                vmMapEntity.Coordinates.Add(tempCoord);
            }

            form.ApplyTo(vmMapEntity);

            await _context.SaveChangesAsync(ct);

            return vmMapEntity.ToVmMap();
        }

        public async Task<bool> DeleteMapAsync(Guid mapId, CancellationToken ct)
        {
            var vmMapEntity = await _context.Maps
                .Include(m => m.Coordinates)
                .Where(m => m.Id == mapId)
                .SingleOrDefaultAsync(ct);

            if (vmMapEntity == null)
                throw new EntityNotFoundException<VmMap>();

            // As for an update, the caller must be able to manage every team the Map is on.
            if (!await CanManageMapsForTeamsAsync(vmMapEntity.TeamIds, vmMapEntity.ViewId, ct))
                throw new ForbiddenException();

            _context.Maps.Remove(vmMapEntity);
            await _context.SaveChangesAsync(ct);

            return true;
        }

        public async Task<SimpleTeam[]> GetTeamsAsync(Guid viewId, CancellationToken ct)
        {
            var teams = await _playerService.GetTeamsByViewIdAsync(viewId, ct);

            // View doesn't exist in Player API
            if (teams == null)
                return null;

            var retTeams = new List<SimpleTeam>();
            foreach (var team in teams)
            {
                retTeams.Add(new SimpleTeam((Guid)team.Id, team.Name));
            }

            return retTeams.ToArray();
        }

        public Task<EffectiveNetworkPermission> GetEffectiveNetworkPermissions(
            Guid viewId, IEnumerable<Guid> vmTeamIds,
            Domain.Models.VmType providerType, string providerInstanceId,
            CancellationToken ct)
            => _networkService.GetEffectiveNetworkPermissions(viewId, vmTeamIds, providerType, providerInstanceId, ct);

        #region Private

        // order the vms by name honoring trailing number as a number (i.e. abc1, abc2, abc10, abc11)
        private List<Domain.Models.Vm> sortVmsByNumber(List<Domain.Models.Vm> list)
        {
            var numchars = new char[] { '0', '1', '2', '3', '4', '5', '6', '7', '8', '9' };

            return list
                .OrderBy(v => v.Name.TrimEnd(numchars))
                .ThenBy(v => v.Name.TrimEnd(numchars).Length < v.Name.Length ?
                            int.Parse(v.Name.Substring(v.Name.TrimEnd(numchars).Length)) : 0)
                .ToList();
        }

        /// <summary>
        /// Whether the caller may manage a Map assigned to exactly these teams: Map management on every
        /// one of them, or on the View as a whole for a Map with no teams. Every team must be in the View.
        /// </summary>
        private async Task<bool> CanManageMapsForTeamsAsync(IReadOnlyCollection<Guid> teamIds, Guid viewId, CancellationToken ct)
        {
            if (teamIds.Count == 0)
                return await _playerService.CanManageMaps([], [viewId], ct);

            var manageableTeamIds = await _playerService.GetTeamIdsWithPermissionAsync(
                viewId,
                teamIds,
                [AppSystemPermission.ManageMaps],
                [AppViewPermission.ManageViewMaps],
                [AppTeamPermission.ManageTeamMaps],
                ct);

            return teamIds.All(manageableTeamIds.Contains);
        }

        private async Task validateViewAndTeams(List<Guid> teamIDs, Guid viewId, CancellationToken ct)
        {
            // Ensure view exists
            try
            {
                await _playerService.GetViewByIdAsync(viewId, ct);
            }
            catch (Exception)
            {
                throw new ForbiddenException("View does not exist");
            }

            teamIDs ??= [];

            // Make sure all teams exist and are part of this view
            foreach (Guid teamId in teamIDs)
            {
                var team = await _playerService.GetTeamById(teamId);

                if (team == null)
                    throw new ForbiddenException("Team with id " + teamId + " does not exist");

                if (team.ViewId != viewId)
                    throw new ForbiddenException("Team with id " + teamId + " is not a member of the specified view");
            }

            if (!await CanManageMapsForTeamsAsync(teamIDs, viewId, ct))
                throw new ForbiddenException();
        }

        #endregion
    }
}
