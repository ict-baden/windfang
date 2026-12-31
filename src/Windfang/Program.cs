// SPDX-License-Identifier: MIT
// Der Hilfsprozess der Dateiprüfung spricht über die Standardausgabe mit dem Server. Deshalb kommt er vor allem anderen, was dort etwas schreiben könnte.
if (args is ["inspect-worker"]) return await IctBaden.Inspection.Worker.InspectWorker.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), CancellationToken.None);
return await Windfang.Commands.CommandLine.RunAsync(args);
