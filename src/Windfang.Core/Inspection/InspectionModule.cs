// SPDX-License-Identifier: MIT
using IctBaden.Inspection;
using IctBaden.Inspection.Scanners;
using IctBaden.Inspection.Worker;
using Microsoft.Extensions.DependencyInjection;
using Windfang.Core.Operations;
using Windfang.Core.Security;

namespace Windfang.Core.Inspection;

/// <summary>Modul <c>inspection</c>: Warteschlange und Ablauf der Prüfung, Scanner und ihr Zustand.</summary>
public sealed class InspectionModule : IModule
{
    /// <inheritdoc/>
    public string Name => "inspection";

    /// <inheritdoc/>
    public void AddServices(IServiceCollection services, WindfangOptions options)
    {
        services.AddSingleton<InspectionPlaces>();
        services.AddSingleton<InspectionSpace>();
        services.AddSingleton(s => new IsolatedInspector(InspectionPlaces.Worker(s.GetRequiredService<InspectionPlaces>().Unpacked, s.GetRequiredService<InspectionSpace>().Begin)));
        services.AddSingleton<IFileInspector>(s => s.GetRequiredService<IsolatedInspector>());
        services.AddSingleton<IScannerFactory>(s => new ScannerFactory(new ScannerEnvironment { WorkFolder = s.GetRequiredService<InspectionPlaces>().Scanner, Commands = options.ScannerCommands, Demo = options.Demo }, s.GetRequiredService<TimeProvider>()));

        services.AddSingleton<InspectionSignal>();
        services.AddSingleton<ScannerPool>();
        services.AddHostedService(s => s.GetRequiredService<ScannerPool>());
        services.AddSingleton<ScannerService>();
        services.AddSingleton<InspectionService>();
        services.AddSingleton<IInspections>(s => s.GetRequiredService<InspectionService>());
        services.AddSingleton<InspectionQueue>();
        services.AddHostedService(s => s.GetRequiredService<InspectionQueue>());

        services.AddStartupStep<InspectionStart>();
        services.AddRestoreCleanup<InspectionRestore>();
        services.AddSetupStep<ScannerStep>();
        services.AddNoticeSource<InspectionNotices>();
        services.AddMetricSource<InspectionMetrics>();
        services.AddSecretColumn("scanners", "secret");
        services.AddEventTopic(InspectionTopics.Scanners, Permissions.ScannersView);
        services.AddEventTypes("scanner.failed", "scanner.recovered", "inspection.threat");
    }
}
