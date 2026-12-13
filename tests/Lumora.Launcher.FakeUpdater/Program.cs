var versionFile = Path.Combine(Environment.CurrentDirectory, "version.txt");
var version = File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : "missing";
File.AppendAllText(Path.Combine(Environment.CurrentDirectory, "launch.log"), $"{version} {Environment.ProcessId}{Environment.NewLine}");

if (version == "fail")
{
    await Task.Delay(500);
    return 1;
}

if (version == "wait")
{
    await Task.Delay(TimeSpan.FromSeconds(2));
    return 0;
}

await Task.Delay(TimeSpan.FromMinutes(1));
return 0;
