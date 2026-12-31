// SPDX-License-Identifier: MIT
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Audit;
using Windfang.Core.Data;
using Windfang.Core.Operations;
using Windfang.Core.Reports;
using Windfang.Core.Security;

namespace Windfang.Core.Approval;

/// <summary>Modul <c>approval</c>: Freigeben, Ablehnen, Ausnahmen, Vertretung, Notfreigabe und die Freigabestelle.</summary>
public sealed class ApprovalModule : IModule
{
    /// <inheritdoc/>
    public string Name => "approval";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton<ApprovalPeers>();
        services.AddSingleton<ApprovalService>();
        services.AddSingleton<IApprovals>(s => s.GetRequiredService<ApprovalService>());
        services.AddSingleton<IReleaseGate, ReleaseGate>();
        services.AddSingleton<ReleaseDesk>();
        services.AddSingleton(s => new ApprovalMessages(s.GetRequiredService<ApprovalPeers>(), s.GetRequiredService<IRouteRights>(), s.GetRequiredService<IAccessFactory>(), s.GetRequiredService<IMailQueue>(), s.GetRequiredService<ISettings>(), s.GetRequiredService<Clock>()));
        services.AddSingleton(s => new ApprovalDesk(s.GetRequiredService<Db>(), s.GetRequiredService<ApprovalPeers>(), s.GetRequiredService<IEvidence>()));
        services.AddSingleton(s => new DeputyService(s.GetRequiredService<Db>(), s.GetRequiredService<IRouteRights>(), s.GetRequiredService<ApprovalMessages>(), s.GetRequiredService<IAuditLog>(), s.GetRequiredService<Clock>()));
        services.AddNoticeSource<ApprovalNotices>();
        services.AddEventTypes("approval.emergency", "approval.acknowledged");
    }
}
