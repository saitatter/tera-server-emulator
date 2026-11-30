// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Codegen;

string repoRoot = FindRepoRoot(Environment.CurrentDirectory);
string command = args.Length > 0 ? args[0].ToLowerInvariant() : "all";

string tsvPath = Path.Combine(repoRoot, "assets", "protocol", "opcodes.115.02.tsv");
string opcodeOut = Path.Combine(repoRoot, "src", "Tera.Protocol", "Generated", "OpcodeRegistry.g.cs");
string schemasDir = Path.Combine(repoRoot, "schemas");
string packetsOut = Path.Combine(repoRoot, "src", "Tera.Protocol", "Generated");

switch (command)
{
    case "gen-opcodes":
        OpcodeGenerator.Generate(tsvPath, opcodeOut);
        break;
    case "gen-packets":
        PacketGenerator.GenerateAll(schemasDir, packetsOut);
        break;
    case "gen-progress":
        ProgressGenerator.Generate(repoRoot);
        break;
    case "all":
        OpcodeGenerator.Generate(tsvPath, opcodeOut);
        PacketGenerator.GenerateAll(schemasDir, packetsOut);
        ProgressGenerator.Generate(repoRoot);
        break;
    default:
        Console.Error.WriteLine($"Unknown command '{command}'. Use: gen-opcodes | gen-packets | gen-progress | all");
        return 1;
}

return 0;

static string FindRepoRoot(string start)
{
    var dir = new DirectoryInfo(start);
    while (dir is not null)
    {
        if (File.Exists(Path.Combine(dir.FullName, "TeraServerEmulator.sln")))
            return dir.FullName;
        dir = dir.Parent;
    }
    return start;
}
