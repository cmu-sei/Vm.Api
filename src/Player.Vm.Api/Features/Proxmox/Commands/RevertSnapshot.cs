// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Player.Vm.Api.Data;
using Player.Vm.Api.Domain.Proxmox.Services;
using Player.Vm.Api.Domain.Services;
using Player.Vm.Api.Features.Shared.Interfaces;
using Player.Vm.Api.Features.Vms;
using Player.Vm.Api.Infrastructure.Authorization;

namespace Player.Vm.Api.Features.Proxmox.Commands
{
    public class RevertSnapshot
    {
        [DataContract(Name = "RevertProxmoxVirtualMachineSnapshot")]
        public class Command : IRequest<string>, ICheckProxmoxTasksRequest
        {
            [JsonIgnore]
            public Guid Id { get; set; }
            public string SnapshotName { get; set; }
        }

        public class Handler : BaseHandler, IRequestHandler<Command, string>
        {
            private readonly IProxmoxService _proxmoxService;
            private readonly IXApiService _xApiService;

            public Handler(
                VmContext db,
                IPlayerService playerService,
                IVmService vmService,
                IProxmoxService proxmoxService,
                IXApiService xApiService)
                : base(db, playerService, vmService)
            {
                _proxmoxService = proxmoxService;
                _xApiService = xApiService;
            }

            public async Task<string> Handle(Command request, CancellationToken cancellationToken)
            {
                var vm = await GetVm(request.Id, [AppSystemPermission.RevertVms], [AppViewPermission.RevertVms], [], cancellationToken,
                    "You do not have permission to revert this vm.");
                var result = await _proxmoxService.RevertSnapshot(vm.ProxmoxVmInfo, request.SnapshotName);
                await _xApiService.TrackSnapshotRevertedAsync(vm.Id, request.SnapshotName, CancellationToken.None);
                return result;
            }
        }
    }
}
