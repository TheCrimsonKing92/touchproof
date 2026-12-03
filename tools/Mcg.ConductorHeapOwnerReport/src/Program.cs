using System.Text;
using Mcg.ConductorHeapOwnerReport;

Console.OutputEncoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
return ConductorHeapOwnerReportEntryPoint.Run(args, Console.Out, Console.Error);
