using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;

namespace InvokersRu.ControlPanel;

/// <summary>Runs repository PowerShell scripts and git with UTF-8 output.</summary>
internal static class ScriptRunner
{
    public static ProcessStartInfo PowerShell(string repository, string script, IEnumerable<string> arguments)
    {
        var command = new StringBuilder("[Console]::OutputEncoding = [Text.Encoding]::UTF8; $OutputEncoding = New-Object Text.UTF8Encoding $false; & ");
        command.Append(Quote(System.IO.Path.Combine(repository, script)));
        foreach (string argument in arguments)
        {
            command.Append(' ').Append(argument.StartsWith('-') ? argument : Quote(argument));
        }
        command.Append("; exit $LASTEXITCODE");
        ProcessStartInfo info = Base("powershell.exe", repository);
        foreach (string part in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-Command", command.ToString() })
        {
            info.ArgumentList.Add(part);
        }
        return info;
    }

    public static ProcessStartInfo Git(string repository, params string[] arguments)
    {
        ProcessStartInfo info = Base("git", repository);
        info.ArgumentList.Add("-C");
        info.ArgumentList.Add(repository);
        foreach (string argument in arguments) info.ArgumentList.Add(argument);
        return info;
    }

    /// <summary>Runs a process to completion and returns its exit code, stdout and stderr.</summary>
    public static async Task<(int ExitCode, string Output, string Error)> CaptureAsync(ProcessStartInfo info)
    {
        using var process = new Process { StartInfo = info };
        process.Start();
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().ConfigureAwait(false);
        return (process.ExitCode, await output.ConfigureAwait(false), await error.ConfigureAwait(false));
    }

    private static ProcessStartInfo Base(string file, string repository) => new(file)
    {
        UseShellExecute = false,
        RedirectStandardOutput = true,
        RedirectStandardError = true,
        CreateNoWindow = true,
        StandardOutputEncoding = Encoding.UTF8,
        StandardErrorEncoding = Encoding.UTF8,
        WorkingDirectory = repository,
    };

    private static string Quote(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";
}
