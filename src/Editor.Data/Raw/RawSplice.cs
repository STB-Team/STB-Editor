using System.Buffers.Binary;

namespace StbEditor.Data.Raw;

/// <summary>
/// Surgical save: takes the plugin a full writer produced and puts back the original bytes of
/// every record that was not edited, so untouched data survive exactly as they were (no
/// normalisation, no re-compression, unknown subrecords kept). Group sizes are recomputed.
///
/// Valid because existing masters keep their indices (new masters are appended), so FormIDs
/// inside untouched records still mean the same records.
/// </summary>
public static class RawSplice
{
    public static byte[] PreserveHeader(byte[] original, byte[] written)
    {
        static int HeaderEnd(byte[] file)
        {
            var size = BinaryPrimitives.ReadInt32LittleEndian(file.AsSpan(4));
            if (!file.AsSpan(0, 4).SequenceEqual("TES4"u8) || size < 18 || size > file.Length - RawFormat.RecordHeaderSize ||
                !file.AsSpan(RawFormat.RecordHeaderSize, 6).SequenceEqual("HEDR\u000c\0"u8))
                throw new InvalidDataException("Expected TES4 with a leading 12-byte HEDR");
            return RawFormat.RecordHeaderSize + size;
        }
        int oldEnd = HeaderEnd(original), newEnd = HeaderEnd(written);
        var result = oldEnd == newEnd ? written : new byte[checked(written.Length - newEnd + oldEnd)];
        var stats = RawFormat.RecordHeaderSize + 10;
        original.AsSpan(0, stats).CopyTo(result);
        if (result != written)
        {
            written.AsSpan(stats, 8).CopyTo(result.AsSpan(stats));
            written.AsSpan(newEnd).CopyTo(result.AsSpan(oldEnd));
        }
        original.AsSpan(stats + 8, oldEnd - stats - 8).CopyTo(result.AsSpan(stats + 8));
        return result;
    }

    /// <param name="original">The plugin as it was on disk.</param>
    /// <param name="written">The full rewrite with the edits.</param>
    /// <param name="edited">File FormIDs (as stored in the original) whose new bytes must be kept.</param>
    public static byte[] Splice(byte[] original, byte[] written, ISet<uint> edited, out int restored)
    {
        var originals = new Dictionary<(uint Type, uint FormId), (int Offset, int Length)>();
        foreach (var (type, _, formId, offset, size) in RawFormat.RecordHeaders(original))
        {
            if (type == "TES4" || edited.Contains(formId)) continue;
            originals[(TypeKey(type), formId)] = ((int)offset, RawFormat.RecordHeaderSize + (int)size);
        }

        using var output = new MemoryStream(written.Length + written.Length / 8);
        restored = 0;
        CopyRegion(written, 0, written.Length, output, original, originals, ref restored);
        return output.ToArray();
    }

    /// <summary>For in-place record edits only. Keep the original TES4 and group tree, including
    /// empty groups omitted by the writer. New overrides need the writer's tree instead.</summary>
    public static byte[]? ReplaceExisting(byte[] original, byte[] written, ISet<uint> edited, out int untouched)
    {
        untouched = 0;
        var replacements = new Dictionary<(uint, uint), (int, int)>();
        foreach (var (type, _, id, offset, size) in RawFormat.RecordHeaders(written))
        {
            if (type == "TES4" || !edited.Contains(id)) continue;
            replacements.Add((TypeKey(type), id), ((int)offset, RawFormat.RecordHeaderSize + (int)size));
        }
        if (replacements.Count != edited.Count) return null;
        var missing = new HashSet<uint>(edited);
        foreach (var (type, _, id, _, _) in RawFormat.RecordHeaders(original))
        {
            if (type == "TES4") continue;
            if (replacements.ContainsKey((TypeKey(type), id)))
            {
                if (!missing.Remove(id)) throw new InvalidDataException($"Duplicate record {id:X8}");
            }
            else untouched++;
        }
        if (missing.Count != 0) return null;

        using var output = new MemoryStream(original.Length);
        int replaced = 0;
        CopyRegion(original, 0, original.Length, output, written, replacements, ref replaced);
        if (replaced != edited.Count) throw new InvalidDataException("Incomplete in-place record replacement");
        return output.ToArray();
    }

    private static void CopyRegion(byte[] source, int start, int end, MemoryStream output, byte[] original,
        Dictionary<(uint, uint), (int Offset, int Length)> originals, ref int restored)
    {
        var pos = start;
        while (pos + RawFormat.RecordHeaderSize <= end)
        {
            var span = source.AsSpan(pos);
            var type = BinaryPrimitives.ReadUInt32LittleEndian(span);
            var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(span[4..]);

            if (type == GrupKey)
            {
                // Header now, size patched once the children are written.
                var headerAt = (int)output.Position;
                output.Write(source, pos, RawFormat.GroupHeaderSize);
                CopyRegion(source, pos + RawFormat.GroupHeaderSize, pos + size, output, original, originals, ref restored);
                var groupSize = (int)output.Position - headerAt;
                var buffer = output.GetBuffer();
                BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(headerAt + 4), (uint)groupSize);
                pos += size;
                continue;
            }

            var formId = BinaryPrimitives.ReadUInt32LittleEndian(span[12..]);
            var length = RawFormat.RecordHeaderSize + size;

            if (originals.TryGetValue((type, formId), out var orig))
            {
                output.Write(original, orig.Offset, orig.Length);
                restored++;
            }
            else
            {
                output.Write(source, pos, length);
            }

            pos += length;
        }
    }

    private static readonly uint GrupKey = TypeKey("GRUP");

    private static uint TypeKey(string type) =>
        (uint)type[0] | ((uint)type[1] << 8) | ((uint)type[2] << 16) | ((uint)type[3] << 24);
}
