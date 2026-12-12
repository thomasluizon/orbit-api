using Orbit.ChangeListProbe;

var dryRun = args.Contains("--dry-run", StringComparer.Ordinal);
return await ProbeRunner.RunAsync(dryRun);
