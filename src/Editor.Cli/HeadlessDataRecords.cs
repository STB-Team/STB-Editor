using System.Collections;
using System.Text;
using Mutagen.Bethesda.Plugins;
using Mutagen.Bethesda.Strings;
using Noggog;
using StbEditor.Core;

namespace StbEditor.Cli;

internal sealed partial class HeadlessWorkspace
{
    /// <summary>Fields as indented text: plain values on their line, structures and lists below, links with their EditorID.</summary>
    private void Dump(object? value, StringBuilder text, int depth, int max)
    {
        if (value is null || text.Length > max || depth > 7) return;
        var indent = new string(' ', depth * 2);
        foreach (var property in RecordFields.PropertiesOf(value))
        {
            if (text.Length > max) { text.AppendLine($"{indent}… (cut at {max} characters)"); return; }
            if (property.PropertyType == typeof(Type) || property.Name is "FormKey" or "IsCompressed" or "VersionControl" or "FormVersion" or "Version2" or "MajorRecordFlagsRaw" or "SkyrimMajorRecordFlags") continue;
            object? v;
            try { v = property.GetValue(value); } catch { continue; }
            if (v is null) continue;
            WriteValue(property.Name, v, text, depth, max);
        }
    }

    private void WriteValue(string name, object v, StringBuilder text, int depth, int max)
    {
        var indent = new string(' ', depth * 2);
        switch (v)
        {
            case Mutagen.Bethesda.Plugins.Assets.IAssetLinkGetter asset:
                text.AppendLine($"{indent}{name}: {asset.GivenPath}");
                return;
            case IFormLinkGetter link:
                text.AppendLine($"{indent}{name}: {(link.FormKeyNullable is { IsNull: false } k ? $"{Label(k)} [{Id(k)}]" : "none")}");
                return;
            case string or ITranslatedStringGetter or Enum or float or double or bool or P3Float or P2Float or System.Drawing.Color:
                text.AppendLine($"{indent}{name}: {RecordFields.Repr(v)}");
                return;
            case ReadOnlyMemory<byte> bytes:
                text.AppendLine($"{indent}{name}: {Convert.ToHexString(bytes.Span[..Math.Min(bytes.Length, 32)])}{(bytes.Length > 32 ? "…" : "")}");
                return;
            case byte[] raw:
                text.AppendLine($"{indent}{name}: {Convert.ToHexString(raw.AsSpan(0, Math.Min(raw.Length, 32)))}{(raw.Length > 32 ? "…" : "")}");
                return;
        }
        // Plain values and small structs (points, colours): one line — a P3Int16's own Point would recurse forever.
        if (v.GetType().IsValueType && !RecordFields.IsComposite(v) || v is IFormattable && !RecordFields.IsComposite(v))
        {
            text.AppendLine($"{indent}{name}: {RecordFields.Repr(v)}");
            return;
        }
        if (v is IEnumerable list)
        {
            var items = list.Cast<object?>().ToList();
            if (items.Count == 0) return;
            text.AppendLine($"{indent}{name} ({items.Count}):");
            for (var i = 0; i < Math.Min(items.Count, 60); i++)
            {
                if (items[i] is not { } item) continue;
                WriteValue($"[{i}]", item, text, depth + 1, max);
                if (text.Length > max) return;
            }
            if (items.Count > 60) text.AppendLine($"{indent}  … {items.Count - 60} more");
            return;
        }
        text.AppendLine($"{indent}{name}:");
        Dump(v, text, depth + 1, max);
    }
}
