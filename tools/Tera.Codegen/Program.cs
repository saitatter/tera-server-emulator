// SPDX-License-Identifier: AGPL-3.0-only

using Tera.Codegen;
using Tera.DataCenter;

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
    case "extract-dc-key":
    {
        var extracted = DataCenterKeyExtractor.ExtractFromRunningTera();
        if (extracted is null)
        {
            Console.Error.WriteLine("[extract-dc-key] Could not find key/IV pattern in running TERA.exe.");
            return 1;
        }
        string keyHex = Convert.ToHexString(extracted.Value.Key);
        string ivHex = Convert.ToHexString(extracted.Value.Iv);
        Console.WriteLine($"[extract-dc-key] KEY = {keyHex}");
        Console.WriteLine($"[extract-dc-key] IV  = {ivHex}");
        break;
    }
    case "export-data":
    {
        string dcPath = args.Length > 1 ? args[1] : @"C:\Games\Tera-115.02-GF\Tera\Client\S1Game\S1Data\DataCenter_Final_EUR.dat";
        string outDir = Path.Combine(repoRoot, "data", "game_data");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var catalog = GameDataCatalog.LoadFromEncryptedFile(dcPath);
        catalog.ExportToDirectory(outDir);
        sw.Stop();
        Console.WriteLine($"[export-data] Exported {catalog.SkillTemplateCount} skill sets and {catalog.NpcTemplateCount} NPC templates to {outDir} in {sw.ElapsedMilliseconds} ms.");
        break;
    }
    case "probe-dc":
    {
        string dcPath = args.Length > 1 ? args[1] : @"C:\Games\Tera-115.02-GF\Tera\Client\S1Game\S1Data\DataCenter_Final_EUR.dat";
        byte[] key = args.Length > 2 ? Convert.FromHexString(args[2]) : DataCenterCrypto.Gf115Key;
        byte[] iv = args.Length > 3 ? Convert.FromHexString(args[3]) : DataCenterCrypto.Gf115Iv;
        if (!File.Exists(dcPath))
        {
            Console.Error.WriteLine($"DataCenter file not found: {dcPath}");
            return 1;
        }
        var doc = DataCenterReader.LoadEncryptedFile(dcPath, key, iv);
        var sheets = doc.GetSheetNames();
        Console.WriteLine($"[probe-dc] Parsed DataCenter v{doc.Version}: {sheets.Count} sheet types, {doc.ElementSegments.Length} element segments, {doc.AttributeSegments.Length} attribute segments.");
        Console.WriteLine($"[probe-dc] Skill sheets: {string.Join(", ", sheets.Where(s => s.Contains("Skill", StringComparison.OrdinalIgnoreCase)).Take(20))}");
        Console.WriteLine($"[probe-dc] Npc sheets  : {string.Join(", ", sheets.Where(s => s.Contains("Npc", StringComparison.OrdinalIgnoreCase) || s.Contains("Spawn", StringComparison.OrdinalIgnoreCase) || s.Contains("Territory", StringComparison.OrdinalIgnoreCase)).Take(20))}");

        foreach (string probe in new[] { "SkillData", "LearnSkill", "NpcData" })
        {
            var firstSheet = doc.GetSheets(probe).FirstOrDefault();
            if (firstSheet.NameIndex == 0) continue;
            var firstChild = doc.GetChildren(firstSheet).FirstOrDefault();
            var attrs = doc.GetAttributes(firstChild).Select(a => $"{a.Name}={a.Value}").Take(12);
            Console.WriteLine($"[probe-dc] {probe} -> <{doc.GetName(firstChild.NameIndex)}> {string.Join(", ", attrs)}");
            var grandChild = doc.GetChildren(firstChild).FirstOrDefault();
            if (grandChild.NameIndex != 0)
            {
                var gAttrs = doc.GetAttributes(grandChild).Select(a => $"{a.Name}={a.Value}").Take(12);
                Console.WriteLine($"[probe-dc]   child <{doc.GetName(grandChild.NameIndex)}> {string.Join(", ", gAttrs)}");
            }
        }
        break;
    }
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
