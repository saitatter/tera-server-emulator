// SPDX-License-Identifier: AGPL-3.0-only

using System.Text;
using System.Text.RegularExpressions;

namespace Tera.Codegen;

/// <summary>
/// Compiles declarative .prot packet schema files into strongly-typed C# packet records
/// with PacketReader/PacketWriter Encode and Decode methods.
/// </summary>
public static partial class PacketGenerator
{
    private sealed record FieldDef(string Type, string Name, string? DefaultValue);
    private sealed record TypeDef(string Kind, string Name, List<FieldDef> Fields);

    // During migration, these files describe layouts still implemented by the
    // handwritten C# serializers. Both generators parse and validate every schema.
    private const string HandwrittenCSharp = "# csharp: handwritten";

    private static List<(string Path, List<TypeDef> Definitions, bool Handwritten)> LoadSchemas(string schemasDir)
    {
        var result = new List<(string, List<TypeDef>, bool)>();
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (string file in Directory.GetFiles(schemasDir, "*.prot").OrderBy(x => x, StringComparer.Ordinal))
        {
            var defs = ParseSchema(file);
            foreach (var def in defs)
            {
                if (!names.TryAdd(def.Name, file))
                    throw new FormatException($"Duplicate definition {def.Name}: {names[def.Name]} and {file}");
            }
            bool handwritten = File.ReadLines(file).Any(line => line.Trim() == HandwrittenCSharp);
            result.Add((file, defs, handwritten));
        }
        return result;
    }

    public static void GenerateAll(string schemasDir, string outputDir)
    {
        Directory.CreateDirectory(outputDir);
        int totalPackets = 0;

        foreach (var (file, defs, handwritten) in LoadSchemas(schemasDir))
        {
            if (handwritten) continue;
            string domain = Path.GetFileNameWithoutExtension(file);
            string pascalDomain = char.ToUpperInvariant(domain[0]) + domain[1..];
            string code = EmitCSharp(pascalDomain, Path.GetFileName(file), defs);
            string outPath = Path.Combine(outputDir, $"{pascalDomain}Packets.g.cs");
            File.WriteAllText(outPath, code.TrimEnd() + Environment.NewLine, new UTF8Encoding(false));
            int pktCount = defs.Count(d => d.Kind == "packet");
            totalPackets += pktCount;
            Console.WriteLine($"[gen-packets] {Path.GetFileName(file)} -> {Path.GetFileName(outPath)} ({pktCount} packets, {defs.Count - pktCount} structs)");
        }

        Console.WriteLine($"[gen-packets] Total generated packets: {totalPackets}");
    }

    public static HashSet<string> GetDefinedPacketNames(string schemasDir)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (!Directory.Exists(schemasDir)) return names;

        // ProgressGenerator's "Generated schema" column tracks C# generation.
        foreach (var (_, definitions, handwritten) in LoadSchemas(schemasDir))
        {
            if (handwritten) continue;
            foreach (var def in definitions)
            {
                if (def.Kind == "packet")
                    names.Add(def.Name);
            }
        }
        return names;
    }

    private static List<TypeDef> ParseSchema(string path)
    {
        var result = new List<TypeDef>();
        TypeDef? current = null;

        foreach (string raw in File.ReadLines(path))
        {
            int hashIdx = raw.IndexOf('#');
            string line = (hashIdx >= 0 ? raw[..hashIdx] : raw).Trim();
            if (line.Length == 0) continue;

            if (current is null)
            {
                var m = HeaderRegex().Match(line);
                if (!m.Success)
                    throw new FormatException($"Invalid schema header in {path}: '{line}'");
                current = new TypeDef(m.Groups[1].Value, m.Groups[2].Value, []);
            }
            else if (line == "}")
            {
                result.Add(current);
                current = null;
            }
            else
            {
                string cleaned = line.TrimEnd(';').Trim();
                var m = FieldRegex().Match(cleaned);
                if (!m.Success)
                    throw new FormatException($"Invalid field in {path}: '{line}'");
                string? defVal = m.Groups[3].Success ? m.Groups[3].Value.Trim() : null;
                string name = m.Groups[2].Value;
                if (current.Fields.Any(field => field.Name == name))
                    throw new FormatException($"Duplicate field {name} in {path}: {current.Name}");
                current.Fields.Add(new FieldDef(m.Groups[1].Value, name, defVal));
            }
        }

        if (current is not null)
            throw new FormatException($"Unclosed definition {current.Name} in {path}");
        return result;
    }

    private static string EmitCSharp(string pascalDomain, string sourceFile, List<TypeDef> defs)
    {
        var structMap = defs.Where(d => d.Kind == "struct").ToDictionary(d => d.Name, StringComparer.Ordinal);

        var sb = new StringBuilder(16 * 1024);
        sb.AppendLine("// SPDX-License-Identifier: AGPL-3.0-only");
        sb.AppendLine("// <auto-generated>");
        sb.AppendLine($"// Generated by Tera.Codegen from schemas/{sourceFile}.");
        sb.AppendLine("// Do not edit by hand; run `dotnet run --project tools/Tera.Codegen -- gen-packets`.");
        sb.AppendLine("// </auto-generated>");
        sb.AppendLine();
        sb.AppendLine("namespace Tera.Protocol.Generated;");
        sb.AppendLine();

        foreach (var def in defs)
        {
            string className = def.Kind == "packet" ? ToPascalPacketName(def.Name) : def.Name;
            sb.AppendLine($"public sealed record {className}");
            sb.AppendLine("{");

            foreach (var f in def.Fields)
            {
                if (f.Type.StartsWith("pad<", StringComparison.Ordinal)) continue;
                string csType = MapCSharpType(f.Type, structMap);
                string defaultInit = f.DefaultValue is not null
                    ? $" = {f.DefaultValue};"
                    : GetDefaultInitializer(f.Type, structMap);
                sb.AppendLine($"    public {csType} {f.Name} {{ get; init; }}{defaultInit}");
            }

            if (def.Kind == "packet")
            {
                sb.AppendLine();
                sb.AppendLine($"    public const GameOpcode DefaultOpcode = GameOpcode.{def.Name};");
                sb.AppendLine();
                sb.AppendLine($"    public byte[] Encode() => Encode((ushort)DefaultOpcode);");
                sb.AppendLine();
                sb.AppendLine("    public byte[] Encode(ushort opcode)");
                sb.AppendLine("    {");
                sb.AppendLine("        var writer = new PacketWriter(opcode, 128);");
                EmitWriteBody(sb, def.Fields, structMap, "        ", "");
                sb.AppendLine("        return writer.ToArray();");
                sb.AppendLine("    }");

                sb.AppendLine();
                sb.AppendLine($"    public static {className} Decode(ReadOnlySpan<byte> fullPacket)");
                sb.AppendLine("    {");
                sb.AppendLine("        var reader = new PacketReader(fullPacket);");
                EmitDecodeBody(sb, className, def.Fields, structMap);
                sb.AppendLine("    }");
            }
            else
            {
                sb.AppendLine();
                sb.AppendLine($"    internal void WriteTo(PacketWriter writer)");
                sb.AppendLine("    {");
                EmitWriteBody(sb, def.Fields, structMap, "        ", "");
                sb.AppendLine("    }");

                sb.AppendLine();
                sb.AppendLine($"    internal static {className} DecodeFrom(ref PacketReader reader)");
                sb.AppendLine("    {");
                EmitDecodeBody(sb, className, def.Fields, structMap);
                sb.AppendLine("    }");
            }

            sb.AppendLine("}");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static void EmitWriteBody(
        StringBuilder sb,
        List<FieldDef> fields,
        Dictionary<string, TypeDef> structs,
        string indent,
        string prefix)
    {
        var deferred = new List<(FieldDef Field, string OffsetVar)>();

        foreach (var f in fields)
        {
            string access = prefix + f.Name;
            if (f.Type == "string")
            {
                string varName = $"off_{f.Name}";
                sb.AppendLine($"{indent}int {varName} = writer.ReserveOffset();");
                deferred.Add((f, varName));
            }
            else if (f.Type is "bytes" or "blob")
            {
                string varName = $"off_{f.Name}";
                sb.AppendLine($"{indent}int {varName} = writer.ReserveOffset();");
                sb.AppendLine($"{indent}writer.WriteUInt16((ushort){access}.Length);");
                deferred.Add((f, varName));
            }
            else if (f.Type.StartsWith("array<", StringComparison.Ordinal))
            {
                string varName = $"off_{f.Name}";
                sb.AppendLine($"{indent}writer.WriteUInt16((ushort){access}.Count);");
                sb.AppendLine($"{indent}int {varName} = writer.ReserveOffset();");
                deferred.Add((f, varName));
            }
            else if (f.Type.StartsWith("pad<", StringComparison.Ordinal))
            {
                int n = int.Parse(f.Type[4..^1]);
                sb.AppendLine($"{indent}writer.WriteBytes(new byte[{n}]);");
            }
            else if (f.Type.StartsWith("fixedbytes<", StringComparison.Ordinal))
            {
                int n = int.Parse(f.Type[11..^1]);
                sb.AppendLine($"{indent}{{ byte[] _fb = new byte[{n}]; Array.Copy({access}, _fb, Math.Min({access}.Length, {n})); writer.WriteBytes(_fb); }}");
            }
            else if (structs.ContainsKey(f.Type))
            {
                sb.AppendLine($"{indent}{access}.WriteTo(writer);");
            }
            else
            {
                sb.AppendLine($"{indent}writer.{WriteMethod(f.Type)}({access});");
            }
        }

        foreach (var (f, offVar) in deferred)
        {
            string access = prefix + f.Name;
            if (f.Type == "string")
            {
                sb.AppendLine($"{indent}writer.PatchOffsetHere({offVar});");
                sb.AppendLine($"{indent}writer.WriteUtf16String({access});");
            }
            else if (f.Type is "bytes" or "blob")
            {
                if (f.Type == "blob")
                    sb.AppendLine($"{indent}writer.PatchOffsetHere({offVar}); writer.WriteBytes({access});");
                else
                    sb.AppendLine($"{indent}if ({access}.Length > 0) {{ writer.PatchOffsetHere({offVar}); writer.WriteBytes({access}); }}");
            }
            else if (f.Type.StartsWith("array<", StringComparison.Ordinal))
            {
                string elemType = f.Type[6..^1];
                var elemDef = structs[elemType];
                string prevVar = $"prev_{f.Name}";
                string idxVar = $"idx_{f.Name}";
                string itemVar = $"item_{f.Name}";

                sb.AppendLine($"{indent}int {prevVar} = -1;");
                sb.AppendLine($"{indent}for (int {idxVar} = 0; {idxVar} < {access}.Count; {idxVar}++)");
                sb.AppendLine($"{indent}{{");
                sb.AppendLine($"{indent}    var {itemVar} = {access}[{idxVar}];");
                sb.AppendLine($"{indent}    if ({idxVar} == 0) writer.PatchOffsetHere({offVar}); else writer.PatchOffsetHere({prevVar});");
                sb.AppendLine($"{indent}    int here_{f.Name} = writer.Position;");
                sb.AppendLine($"{indent}    writer.WriteUInt16((ushort)here_{f.Name});");
                sb.AppendLine($"{indent}    {prevVar} = writer.ReserveOffset();");
                EmitWriteBody(sb, elemDef.Fields, structs, indent + "    ", itemVar + ".");
                sb.AppendLine($"{indent}}}");
            }
        }
    }

    private static void EmitDecodeBody(StringBuilder sb, string className, List<FieldDef> fields, Dictionary<string, TypeDef> structs)
    {
        var deferredReads = new List<(FieldDef Field, string OffsetVar, string? CountVar)>();

        foreach (var f in fields)
        {
            if (f.Type == "string")
            {
                string off = $"off_{f.Name}";
                sb.AppendLine($"        ushort {off} = reader.ReadUInt16();");
                deferredReads.Add((f, off, null));
            }
            else if (f.Type is "bytes" or "blob")
            {
                string off = $"off_{f.Name}";
                string cnt = $"cnt_{f.Name}";
                sb.AppendLine($"        ushort {off} = reader.ReadUInt16();");
                sb.AppendLine($"        ushort {cnt} = reader.ReadUInt16();");
                deferredReads.Add((f, off, cnt));
            }
            else if (f.Type.StartsWith("array<", StringComparison.Ordinal))
            {
                string cnt = $"cnt_{f.Name}";
                string off = $"off_{f.Name}";
                sb.AppendLine($"        ushort {cnt} = reader.ReadUInt16();");
                sb.AppendLine($"        ushort {off} = reader.ReadUInt16();");
                deferredReads.Add((f, off, cnt));
            }
            else if (f.Type.StartsWith("pad<", StringComparison.Ordinal))
            {
                int n = int.Parse(f.Type[4..^1]);
                sb.AppendLine($"        reader.Skip({n});");
            }
            else if (f.Type.StartsWith("fixedbytes<", StringComparison.Ordinal))
            {
                int n = int.Parse(f.Type[11..^1]);
                sb.AppendLine($"        byte[] v_{f.Name} = reader.ReadBytes({n}).ToArray();");
            }
            else if (structs.ContainsKey(f.Type))
            {
                sb.AppendLine($"        {f.Type} v_{f.Name} = {f.Type}.DecodeFrom(ref reader);");
            }
            else
            {
                sb.AppendLine($"        {MapCSharpType(f.Type, structs)} v_{f.Name} = reader.{ReadMethod(f.Type)}();");
            }
        }

        foreach (var (f, off, cnt) in deferredReads)
        {
            if (f.Type == "string")
                sb.AppendLine($"        string v_{f.Name} = reader.ReadUtf16StringAt({off});");
            else if (f.Type is "bytes" or "blob")
                sb.AppendLine($"        byte[] v_{f.Name} = reader.ReadBytesAt({off}, {cnt!}).ToArray();");
            else if (f.Type.StartsWith("array<", StringComparison.Ordinal))
            {
                string elemType = f.Type[6..^1];
                sb.AppendLine($"        var v_{f.Name} = new List<{elemType}>({cnt!});");
                sb.AppendLine($"        ushort cur_{f.Name} = {off};");
                sb.AppendLine($"        for (int i_{f.Name} = 0; i_{f.Name} < {cnt!} && cur_{f.Name} >= PacketReader.HeaderSize; i_{f.Name}++)");
                sb.AppendLine("        {");
                sb.AppendLine($"            reader.Position = cur_{f.Name};");
                sb.AppendLine("            _ = reader.ReadUInt16();");
                sb.AppendLine($"            ushort next_{f.Name} = reader.ReadUInt16();");
                sb.AppendLine($"            v_{f.Name}.Add({elemType}.DecodeFrom(ref reader));");
                sb.AppendLine($"            if (next_{f.Name} <= cur_{f.Name}) break;");
                sb.AppendLine($"            cur_{f.Name} = next_{f.Name};");
                sb.AppendLine("        }");
            }
        }

        sb.AppendLine($"        return new {className}");
        sb.AppendLine("        {");
        foreach (var f in fields)
        {
            if (f.Type.StartsWith("pad<", StringComparison.Ordinal)) continue;
            sb.AppendLine($"            {f.Name} = v_{f.Name},");
        }
        sb.AppendLine("        };");
    }

    internal static string ToPascalPacketName(string opcodeName)
    {
        var sb = new StringBuilder();
        foreach (string part in opcodeName.Split('_', StringSplitOptions.RemoveEmptyEntries))
        {
            sb.Append(char.ToUpperInvariant(part[0]));
            if (part.Length > 1)
                sb.Append(part[1..].ToLowerInvariant());
        }
        sb.Append("Packet");
        return sb.ToString();
    }

    private static string MapCSharpType(string t, Dictionary<string, TypeDef> structs) => t switch
    {
        "bool" => "bool",
        "byte" => "byte",
        "int16" => "short",
        "uint16" => "ushort",
        "int32" => "int",
        "uint32" => "uint",
        "int64" => "long",
        "uint64" => "ulong",
        "float" => "float",
        "string" => "string",
        "bytes" or "blob" => "byte[]",
        _ when t.StartsWith("fixedbytes<", StringComparison.Ordinal) => "byte[]",
        _ when t.StartsWith("array<", StringComparison.Ordinal) => $"IReadOnlyList<{t[6..^1]}>",
        _ when structs.ContainsKey(t) => t,
        _ => throw new NotSupportedException($"Unsupported schema type: {t}")
    };

    private static string GetDefaultInitializer(string t, Dictionary<string, TypeDef> structs) => t switch
    {
        "string" => " = string.Empty;",
        "bytes" or "blob" => " = [];",
        _ when t.StartsWith("fixedbytes<", StringComparison.Ordinal) => $" = new byte[{t[11..^1]}];",
        _ when t.StartsWith("array<", StringComparison.Ordinal) => " = [];",
        _ when structs.ContainsKey(t) => " = new();",
        _ => string.Empty
    };

    private static string WriteMethod(string t) => t switch
    {
        "bool" => "WriteBool",
        "byte" => "WriteByte",
        "int16" => "WriteInt16",
        "uint16" => "WriteUInt16",
        "int32" => "WriteInt32",
        "uint32" => "WriteUInt32",
        "int64" => "WriteInt64",
        "uint64" => "WriteUInt64",
        "float" => "WriteSingle",
        _ => throw new NotSupportedException($"Unsupported write type: {t}")
    };

    private static string ReadMethod(string t) => t switch
    {
        "bool" => "ReadBool",
        "byte" => "ReadByte",
        "int16" => "ReadInt16",
        "uint16" => "ReadUInt16",
        "int32" => "ReadInt32",
        "uint32" => "ReadUInt32",
        "int64" => "ReadInt64",
        "uint64" => "ReadUInt64",
        "float" => "ReadSingle",
        _ => throw new NotSupportedException($"Unsupported read type: {t}")
    };

    [GeneratedRegex(@"^(packet|struct)\s+([A-Za-z0-9_]+)\s*\{$")]
    private static partial Regex HeaderRegex();

    [GeneratedRegex(@"^([A-Za-z0-9_<>]+)\s+([A-Za-z0-9_]+)(?:\s*=\s*(.+))?$")]
    private static partial Regex FieldRegex();
}
