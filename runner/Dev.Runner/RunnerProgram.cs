using System.Diagnostics;

namespace Dev.Runner;

public static class RunnerProgram
{
    /// <summary>"Dev.Runner hook &lt;uuid&gt;" is the command of the Claude Code hooks; anything else starts the page link.</summary>
    public static async Task<int> Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "hook")
            return HookRecorder.Run(args[1..], Console.In, Environment.GetEnvironmentVariable);
        RunnerConfig config;
        try { config = RunnerConfig.FromEnvironment(Environment.GetEnvironmentVariable); }
        catch (InvalidOperationException e) { Console.Error.WriteLine(e.Message); return 2; }
        var app = RunnerApp.Build(config, HookPrefix(), "http://" + config.Listen);
        await app.RunAsync();
        return 0;
    }

    /// <summary>How a hook starts this program again: its own binary, or "dotnet &lt;dll&gt;" when run from the dll. Quoted for the shell.</summary>
    public static string HookPrefix()
    {
        var exe = Environment.ProcessPath ?? "Dev.Runner";
        var parts = Path.GetFileNameWithoutExtension(exe) == "dotnet"
            ? new[] { exe, typeof(RunnerProgram).Assembly.Location }
            : new[] { exe };
        return string.Join(' ', parts.Select(p => "'" + p.Replace("'", "'\\''") + "'"));
    }
}
