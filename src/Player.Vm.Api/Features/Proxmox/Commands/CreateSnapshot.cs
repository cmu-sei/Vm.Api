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
using Player.Vm.Api.Features.Vms;
using Player.Vm.Api.Infrastructure.Authorization;

namespace Player.Vm.Api.Features.Proxmox.Commands
{
    public class CreateSnapshot
    {
        [DataContract(Name = "CreateProxmoxVirtualMachineSnapshot")]
        public class Command : IRequest<string>
        {
            [JsonIgnore]
            public Guid Id { get; set; }
            public string SnapshotName { get; set; }
            public string Description { get; set; }
            public bool IncludeRam { get; set; }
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
                    "You do not have permission to manage snapshots for this vm.");
                var result = await _proxmoxService.CreateSnapshot(
                    vm.ProxmoxVmInfo,
                    request.SnapshotName,
                    request.Description,
                    request.IncludeRam);
                await _xApiService.TrackSnapshotCreatedAsync(vm.Id, request.SnapshotName, CancellationToken.None);
                return result;
            }
        }
    }
}
