using Shoggoth.Core.Board;
using Shoggoth.Core.Llm;
using Shoggoth.Core.Tools;

namespace Shoggoth.Core.Review;

public sealed class CheckBuildTool(ProjectBuildMonitor builds) : ITool
{
    public ToolDefinition Definition { get; } = new()
    {
        Name = "check_build",
        Description = "Check the latest shared source snapshot with the configured compiler and linker. " +
            "Returns its hash and real diagnostics. No commands or paths. When enabled, the Win64 host runs the EXE in AppContainer and checks startup, window, frames, keyboard input, gravity and clean shutdown.",
        ParametersJsonSchema = """{"type":"object","properties":{},"additionalProperties":false}""",
    };

    public async Task<string> ExecuteAsync(string argumentsJson, ToolContext context, CancellationToken cancellationToken = default)
    {
        var proof = await builds.CheckAsync(cancellationToken);
        var summary = ProjectBuildMonitor.Describe(proof);
        return proof.Success ? summary : context.Fail("Error: " + summary);
    }
}
