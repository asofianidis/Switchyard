using System.IO.Pipes;
using System.Text;

namespace Switchyard.Core.Orchestration;

/// <summary>
/// The side of Switchyard's tools that an agent starts. Every agent can start an MCP server that talks over stdio, so the app's
/// own executable is one: it passes what it reads on to the app that is running, and brings back the answers.
/// </summary>
public static class ToolBridge
{
    public const string Argument = "--agent-tools";
    internal const string TokenVariable = "SWITCHYARD_TOOLS_TOKEN";

    public static bool Handles(string[] args) => args is [Argument, _];

    /// <summary>Runs until either side is done. Returns the exit code.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        try
        {
            await using var pipe = new NamedPipeClientStream(".", args[1], PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await pipe.ConnectAsync(10_000);
            await pipe.WriteAsync(Encoding.UTF8.GetBytes(Environment.GetEnvironmentVariable(TokenVariable) + "\n"));
            await using var input = Console.OpenStandardInput();
            await using var output = Console.OpenStandardOutput();
            // Reading the input can block for good, so it gets a thread that does not keep the process alive.
            await Task.WhenAny(Task.Run(() => input.CopyToAsync(pipe)), pipe.CopyToAsync(output));
            return 0;
        }
        catch (Exception e) when (e is IOException or TimeoutException or UnauthorizedAccessException)
        {
            await Console.Error.WriteLineAsync($"Switchyard could not be reached: {e.Message}");
            return 1;
        }
    }
}
