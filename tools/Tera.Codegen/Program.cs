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
        string dcPath = ResolveDataCenterPath(args.Length > 1 ? args[1] : null, repoRoot);
        string outDir = Path.Combine(repoRoot, "data", "game_data");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var catalog = GameDataCatalog.LoadFromEncryptedFile(dcPath);
        catalog.ExportToDirectory(outDir);
        sw.Stop();
        Console.WriteLine($"[export-data] Exported {catalog.SkillTemplateCount} skill sets, {catalog.NpcTemplateCount} NPC templates, {catalog.SpawnPointCount} spawns, and {catalog.QuestCount} quests to {outDir} in {sw.ElapsedMilliseconds} ms.");
        break;
    }
    case "import-world-content":
    {
        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: import-world-content <local-datasheet-directory> [DataCenter path]");
            return 1;
        }
        string dcPath = ResolveDataCenterPath(args.Length > 2 ? args[2] : null, repoRoot);
        var catalog = GameDataCatalog.LoadFromEncryptedFile(dcPath);
        WorldContentImporter.Import(args[1], catalog, Path.Combine(repoRoot, "data", "world_content.local.json"));
        break;
    }
    case "probe-dc":
    {
        string dcPath = ResolveDataCenterPath(args.Length > 1 ? args[1] : null, repoRoot);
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
        Console.WriteLine($"[probe-dc] Quest sheets: {string.Join(", ", sheets.Where(s => s.Contains("Quest", StringComparison.OrdinalIgnoreCase)).Take(25))}");
        Console.WriteLine($"[probe-dc] World sheets: {string.Join(", ", sheets.Where(s => s.Contains("World", StringComparison.OrdinalIgnoreCase) || s.Contains("Continent", StringComparison.OrdinalIgnoreCase) || s.Contains("Area", StringComparison.OrdinalIgnoreCase) || s.Contains("Zone", StringComparison.OrdinalIgnoreCase) || s.Contains("Loc", StringComparison.OrdinalIgnoreCase)).Take(30))}");

        foreach (string probe in new[] { "StrSheet_NpcLoc", "StrSheet_TerritoryLoc", "HuntingZoneAreaList", "Quest", "StrSheet_Quest" })
        {
            var firstSheet = doc.GetSheets(probe).FirstOrDefault();
            if (firstSheet.NameIndex == 0) continue;
            var sAttrs = doc.GetAttributes(firstSheet).Select(a => $"{a.Name}={a.Value}").Take(8);
            var firstChild = doc.GetChildren(firstSheet).FirstOrDefault();
            var attrs = firstChild.NameIndex != 0 ? doc.GetAttributes(firstChild).Select(a => $"{a.Name}={a.Value}").Take(10) : [];
            Console.WriteLine($"[probe-dc] {probe} ({string.Join(", ", sAttrs)}) -> <{doc.GetName(firstChild.NameIndex)}> {string.Join(", ", attrs)}");
            var grandChild = firstChild.NameIndex != 0 ? doc.GetChildren(firstChild).FirstOrDefault() : default;
            if (grandChild.NameIndex != 0)
            {
                var gAttrs = doc.GetAttributes(grandChild).Select(a => $"{a.Name}={a.Value}").Take(10);
                Console.WriteLine($"[probe-dc]   child <{doc.GetName(grandChild.NameIndex)}> {string.Join(", ", gAttrs)}");
            }
        }
        break;
    }
    case "probe-quest":
    {
        int targetQid = args.Length > 1 && int.TryParse(args[1], out int pq) ? pq : 59901;
        string dcPath = ResolveDataCenterPath(args.Length > 2 ? args[2] : null, repoRoot);
        var doc = DataCenterReader.LoadEncryptedFile(dcPath, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        foreach (var sheet in doc.GetSheets("Quest"))
        {
            var attrs = doc.GetAttributes(sheet).ToList();
            if (!attrs.Any(a => a.Name == "id" && a.Value is uint u && (int)u == targetQid))
                continue;
            Console.WriteLine($"<Quest {string.Join(" ", attrs.Select(a => $"{a.Name}={a.Value}"))}>");
            void Dump(DcElement el, int depth)
            {
                if (depth > 4) return;
                string pad = new(' ', depth * 2);
                var ea = doc.GetAttributes(el).Select(a => $"{a.Name}={a.Value}");
                Console.WriteLine($"{pad}<{doc.GetName(el.NameIndex)} {string.Join(" ", ea)}>");
                foreach (var ch in doc.GetChildren(el).Take(12))
                    Dump(ch, depth + 1);
            }
            foreach (var ch in doc.GetChildren(sheet))
                Dump(ch, 1);
            break;
        }
        break;
    }
    case "probe-movies":
    {
        string dcPath = ResolveDataCenterPath(args.Length > 1 ? args[1] : null, repoRoot);
        var doc = DataCenterReader.LoadEncryptedFile(dcPath, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        var movieSheets = doc.GetSheetNames().Where(s => s.Contains("Movie", StringComparison.OrdinalIgnoreCase)).ToList();
        Console.WriteLine($"Movie sheets: {string.Join(", ", movieSheets)}");
        foreach (var sheet in doc.GetSheets("MovieData"))
        {
            foreach (var mg in doc.GetChildren(sheet))
            {
                var mgAttrs = string.Join(" ", doc.GetAttributes(mg).Select(a => $"{a.Name}={a.Value}"));
                foreach (var mv in doc.GetChildren(mg).Take(3))
                {
                    var mvAttrs = string.Join(" ", doc.GetAttributes(mv).Select(a => $"{a.Name}={a.Value}"));
                    if (mvAttrs.Contains("Island", StringComparison.OrdinalIgnoreCase)
                        || mvAttrs.Contains("Stepstone", StringComparison.OrdinalIgnoreCase)
                        || mvAttrs.Contains("SC01", StringComparison.OrdinalIgnoreCase)
                        || mgAttrs.Contains("id=1 ") || mgAttrs == "id=1" || mgAttrs == "id=1000")
                    {
                        Console.WriteLine($"  <MovieGroup {mgAttrs}> -> <{doc.GetName(mv.NameIndex)} {mvAttrs}>");
                    }
                }
            }
        }
        break;
    }
    case "probe-sheet":
    {
        string filter = args.Length > 1 ? args[1] : "";
        string dcPath = ResolveDataCenterPath(args.Length > 2 ? args[2] : null, repoRoot);
        var doc = DataCenterReader.LoadEncryptedFile(dcPath, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        var matched = doc.GetSheetNames().Where(s => s.Contains(filter, StringComparison.OrdinalIgnoreCase)).OrderBy(s => s).ToList();
        Console.WriteLine($"Matched {matched.Count} sheets for '{filter}': {string.Join(", ", matched.Take(40))}");
        foreach (string name in matched.Take(10))
        {
            var sheet = doc.GetSheets(name).FirstOrDefault();
            if (sheet.NameIndex == 0) continue;
            var sAttrs = doc.GetAttributes(sheet).Select(a => $"{a.Name}={a.Value}").Take(8);
            var child = doc.GetChildren(sheet).FirstOrDefault();
            var cAttrs = child.NameIndex != 0 ? doc.GetAttributes(child).Select(a => $"{a.Name}={a.Value}").Take(16) : [];
            Console.WriteLine($"  {name} ({string.Join(", ", sAttrs)}) -> <{doc.GetName(child.NameIndex)}> {string.Join(", ", cAttrs)}");
            var grand = child.NameIndex != 0 ? doc.GetChildren(child).FirstOrDefault() : default;
            if (grand.NameIndex != 0)
            {
                var gAttrs = doc.GetAttributes(grand).Select(a => $"{a.Name}={a.Value}").Take(16);
                Console.WriteLine($"    <{doc.GetName(grand.NameIndex)}> {string.Join(", ", gAttrs)}");
            }
        }
        break;
    }
    case "probe-element":
    {
        string sheetName = args.Length > 1 ? args[1] : "";
        string idFilter = args.Length > 2 ? args[2] : "";
        string dcPath = ResolveDataCenterPath(args.Length > 3 ? args[3] : null, repoRoot);
        var doc = DataCenterReader.LoadEncryptedFile(dcPath, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        int shown = 0;
        void Dump(DcElement elem, int depth)
        {
            string indent = new(' ', depth * 2);
            string attrs = string.Join(" ", doc.GetAttributes(elem).Select(a => $"{a.Name}={a.Value}"));
            Console.WriteLine($"{indent}<{doc.GetName(elem.NameIndex)} {attrs}>");
            if (depth < 4)
                foreach (var child in doc.GetChildren(elem).Take(20))
                    Dump(child, depth + 1);
        }
        void Search(DcElement elem)
        {
            if (shown >= 5) return;
            if (doc.GetAttributes(elem).Any(a => (a.Name is "id" or "questId") && a.Value?.ToString() == idFilter))
            {
                Dump(elem, 0);
                shown++;
                return;
            }
            foreach (var child in doc.GetChildren(elem))
                Search(child);
        }
        foreach (var sheet in doc.GetSheets(sheetName))
            Search(sheet);
        break;
    }
    case "find-string":
    {
        string query = args.Length > 1 ? args[1] : "";
        string dcPath = ResolveDataCenterPath(args.Length > 2 ? args[2] : null, repoRoot);
        byte[] unpacked = DataCenterCrypto.UnpackFile(dcPath, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        var matches = DataCenterStringPatcher.FindStrings(unpacked, query, maxResults: 10);
        Console.WriteLine($"[find-string] Found {matches.Count} match(es) for '{query}':");
        foreach (string match in matches)
            Console.WriteLine($"  --> {match.Replace("\r", "\\r").Replace("\n", "\\n")}");
        break;
    }
    case "patch-datacenter":
    {
        string manifestPath = args.Length > 1 ? args[1] : Path.Combine(repoRoot, "config", "client_datacenter_patches.json");
        string dcPath = ResolveDataCenterPath(args.Length > 2 ? args[2] : null, repoRoot);
        var manifest = DataCenterStringPatcher.LoadManifest(manifestPath);
        int applied = DataCenterStringPatcher.PatchEncryptedFile(dcPath, manifest.StringPatches, DataCenterCrypto.Gf115Key, DataCenterCrypto.Gf115Iv);
        Console.WriteLine($"[patch-datacenter] Applied {applied} string replacement(s) to {dcPath} (backup: {dcPath}{DataCenterStringPatcher.BackupSuffix}).");
        break;
    }
    case "restore-datacenter":
    {
        string dcPath = ResolveDataCenterPath(args.Length > 1 ? args[1] : null, repoRoot);
        bool restored = DataCenterStringPatcher.RestoreBackup(dcPath);
        Console.WriteLine(restored
            ? $"[restore-datacenter] Restored original DataCenter from {dcPath}{DataCenterStringPatcher.BackupSuffix}."
            : $"[restore-datacenter] No backup found at {dcPath}{DataCenterStringPatcher.BackupSuffix}.");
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

static string ResolveDataCenterPath(string? argPath, string repoRoot) =>
    argPath
    ?? Environment.GetEnvironmentVariable("TERA_DATACENTER_PATH")
    ?? Path.Combine(repoRoot, "client", "S1Game", "S1Data", "DataCenter_Final_EUR.dat");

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
