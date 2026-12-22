// Copyright 2026 Carnegie Mellon University. All Rights Reserved.
// Released under a MIT (SEI)-style license. See LICENSE.md in the project root for license information.

using System;
using System.Runtime.Serialization;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using MediatR;
using Player.Vm.Api.Domain.Services;
using Player.Vm.Api.Domain.Vsphere.Services;
using Player.Vm.Api.Features.Vms;
using Player.Vm.Api.Infrastructure.Authorization;
using System.Security.Principal;

namespace Player.Vm.Api.Features.Vsphere
{
    public class DeleteSnapshot
    {
        [DataContract(Name = "DeleteVsphereVirtualMachineSnapshot")]
        public class Command : IRequest<string>
        {
            [JsonIgnore]
            public Guid Id { get; set; }
            public string SnapshotId { get; set; }
        }

        public class Handler : BaseHandler, IRequestHandler<Command, string>
        {
            private readonly IVsphereService _vsphereService;
            private readonly IXApiService _xApiService;

            public Handler(
                IVsphereService vsphereService,
                IVmService vmService,
                IPlayerService playerService,
                IPrincipal principal,
                IViewService viewService,
                IXApiService xApiService) :
                base(vsphereService, playerService, principal, vmService, viewService)
            {
                _vsphereService = vsphereService;
                _xApiService = xApiService;
            }

            public async Task<string> Handle(Command request, CancellationToken cancellationToken)
            {
                var vm = await base.GetVm(request.Id, [AppSystemPermission.RevertVms], [AppViewPermission.RevertVms], [], cancellationToken,
                    "You do not have permission to manage snapshots for this vm.");
                var result = await _vsphereService.DeleteSnapshot(vm.Id, request.SnapshotId);
                await _xApiService.TrackSnapshotDeletedAsync(vm.Id, request.SnapshotId, CancellationToken.None);
                return result;
            }
        }
    }
}
