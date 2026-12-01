// SPDX-License-Identifier: AGPL-3.0-only

using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace Tera.DataCenter;

public sealed record DataCenterStringPatch(string Find, string Replace, string? Note = null);

public sealed record DataCenterPatchManifest(DataCenterStringPatch[] StringPatches);

/// <summary>
/// Clean-room in-place UTF-16LE string patcher for encrypted TERA x64 DataCenter v6 files.
/// Modifies only null-terminated entries inside the string pool (never shifting offsets or
/// hash buckets), verifies structural parsing before writing, and keeps a pristine .orig.bak backup.
/// </summary>
public static class DataCenterStringPatcher
{
    public const string BackupSuffix = ".orig.bak";

    public static DataCenterPatchManifest LoadManifest(string path)
    {
        using var file = File.OpenRead(path);
        return JsonSerializer.Deserialize<DataCenterPatchManifest>(file, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        }) ?? new DataCenterPatchManifest([]);
    }

    public static IReadOnlyList<string> FindStrings(byte[] unpacked, string query, int maxResults = 10)
    {
        var results = new List<string>();
        foreach (var (segStart, segByteLen) in LocateStringSegments(unpacked))
        {
            string seg = Encoding.Unicode.GetString(unpacked, segStart, segByteLen);
            int idx = 0;
            while (results.Count < maxResults
                && (idx = seg.IndexOf(query, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                int start = seg.LastIndexOf('\0', idx) + 1;
                int end = seg.IndexOf('\0', idx);
                if (end < 0) end = seg.Length;
                results.Add(seg[start..end]);
                idx = end + 1;
            }
            if (results.Count >= maxResults)
                break;
        }
        return results;
    }

    /// <summary>
    /// Applies in-place string replacements inside the UTF-16LE string pool of an unpacked DataCenter.
    /// Replacement text must be shorter than or equal in length to the matched text so all offsets remain intact.
    /// </summary>
    public static int PatchUnpacked(byte[] unpacked, IReadOnlyList<DataCenterStringPatch> patches)
    {
        int totalReplacements = 0;
        var segments = LocateStringSegments(unpacked);

        foreach (var patch in patches)
        {
            if (string.IsNullOrEmpty(patch.Find))
                continue;
            if (patch.Replace.Length > patch.Find.Length)
                throw new InvalidOperationException(
                    $"In-place DataCenter patch replacement ({patch.Replace.Length} chars) cannot exceed matched text length ({patch.Find.Length} chars).");

            foreach (var (segStart, segByteLen) in segments)
            {
                int charCount = segByteLen / 2;
                string seg = Encoding.Unicode.GetString(unpacked, segStart, segByteLen);
                int searchFrom = 0;
                bool segmentDirty = false;
                char[]? chars = null;

                while ((searchFrom = seg.IndexOf(patch.Find, searchFrom, StringComparison.Ordinal)) >= 0)
                {
                    int entryStart = seg.LastIndexOf('\0', searchFrom) + 1;
                    int entryEnd = seg.IndexOf('\0', searchFrom);
                    if (entryEnd < 0) entryEnd = charCount;

                    string entry = seg[entryStart..entryEnd];
                    string patchedEntry = entry.Replace(patch.Find, patch.Replace, StringComparison.Ordinal);
                    if (patchedEntry.Length > entry.Length)
                        throw new InvalidOperationException("Patched entry exceeded original capacity.");

                    chars ??= seg.ToCharArray();
                    patchedEntry.CopyTo(0, chars, entryStart, patchedEntry.Length);
                    Array.Fill(chars, '\0', entryStart + patchedEntry.Length, entry.Length - patchedEntry.Length);

                    segmentDirty = true;
                    totalReplacements++;
                    searchFrom = entryEnd + 1;
                }

                if (segmentDirty && chars is not null)
                    Encoding.Unicode.GetBytes(chars, 0, charCount, unpacked, segStart);
            }
        }

        return totalReplacements;
    }

    public static int PatchEncryptedFile(
        string dataCenterPath,
        IReadOnlyList<DataCenterStringPatch> patches,
        ReadOnlySpan<byte> key,
        ReadOnlySpan<byte> iv,
        bool createBackup = true)
    {
        string backupPath = dataCenterPath + BackupSuffix;
        if (createBackup && !File.Exists(backupPath))
            File.Copy(dataCenterPath, backupPath, overwrite: false);

        string sourcePath = File.Exists(backupPath) ? backupPath : dataCenterPath;
        byte[] unpacked = DataCenterCrypto.UnpackFile(sourcePath, key, iv);
        int applied = PatchUnpacked(unpacked, patches);
        if (applied == 0)
            return 0;

        // Verify structural integrity before writing back to disk.
        _ = new DataCenterReader(unpacked).Parse();

        byte[] repacked = DataCenterCrypto.PackBytes(unpacked, key, iv);
        string tempPath = $"{dataCenterPath}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tempPath, repacked);
        File.Move(tempPath, dataCenterPath, overwrite: true);
        return applied;
    }

    public static bool RestoreBackup(string dataCenterPath)
    {
        string backupPath = dataCenterPath + BackupSuffix;
        if (!File.Exists(backupPath))
            return false;
        File.Copy(backupPath, dataCenterPath, overwrite: true);
        return true;
    }

    internal static List<(int ByteOffset, int ByteLength)> LocateStringSegments(byte[] data)
    {
        int offset = 32; // Header (8 * uint32)
        uint unk1Count = ReadU32(data, ref offset);
        offset += (int)unk1Count * 8;

        // Attributes region (12-byte x64 attributes)
        uint attrSegCount = ReadU32(data, ref offset);
        for (int s = 0; s < attrSegCount; s++)
        {
            uint size = ReadU32(data, ref offset);
            _ = ReadU32(data, ref offset);
            offset += (int)size * 12;
        }

        // Elements region (24-byte x64 elements)
        uint elemSegCount = ReadU32(data, ref offset);
        for (int s = 0; s < elemSegCount; s++)
        {
            uint size = ReadU32(data, ref offset);
            _ = ReadU32(data, ref offset);
            offset += (int)size * 24;
        }

        // Strings region
        uint strSegCount = ReadU32(data, ref offset);
        var segments = new List<(int, int)>((int)strSegCount);
        for (int i = 0; i < strSegCount; i++)
        {
            uint charSize = ReadU32(data, ref offset);
            _ = ReadU32(data, ref offset);
            int byteLen = (int)charSize * 2;
            segments.Add((offset, byteLen));
            offset += byteLen;
        }
        return segments;
    }

    private static uint ReadU32(byte[] data, ref int offset)
    {
        uint v = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));
        offset += 4;
        return v;
    }
}
