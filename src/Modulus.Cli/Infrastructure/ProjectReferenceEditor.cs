using System.Xml;

namespace Modulus.Cli.Infrastructure;

/// <summary>
/// Shared, idempotent <c>ProjectReference</c> editing for csproj files. Detection always
/// inspects parsed XML — never raw text — so a comment or unrelated text mentioning a project's
/// file name never causes a required edit to be silently skipped (add), and a real reference
/// spelled with an unusual relative path is never missed (remove). The edit itself is a
/// targeted, minimal text change so unrelated formatting and comments in the file survive
/// untouched. This is the pattern <c>AddConsumerHandler</c> established for wiring the
/// module-to-Integration cross-module reference; <c>AddModuleHandler</c> and
/// <c>RemoveModuleHandler</c> reuse it for the host-to-module wiring.
/// </summary>
public static class ProjectReferenceEditor
{
    /// <summary>
    /// Returns <c>true</c> when <paramref name="csprojXml"/> declares a real <c>ProjectReference</c>
    /// whose <c>Include</c> resolves to <paramref name="expectedCsprojFileName"/>. Parses the XML
    /// so comments and unrelated nodes are ignored, and matches on the file name so it's
    /// independent of how the relative path is spelled and which separator it uses.
    /// </summary>
    public static bool HasReferenceTo(string csprojXml, string expectedCsprojFileName) =>
        ReferenceSpans(csprojXml, expectedCsprojFileName).Count > 0;

    private static List<(int Start, int End)> ReferenceSpans(string xml, string expectedCsprojFileName)
    {
        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < xml.Length; i++)
            if (xml[i] == '\n' || (xml[i] == '\r' && (i + 1 == xml.Length || xml[i + 1] != '\n')))
                lineStarts.Add(i + 1);

        var matches = new List<(int Start, int End)>();
        using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        var position = (IXmlLineInfo)reader;
        int Offset() => lineStarts[position.LineNumber - 1] + position.LinePosition - 1;

        try
        {
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "ProjectReference"
                    || reader.GetAttribute("Include") is not { } include
                    || !string.Equals(FileNameOf(include), expectedCsprojFileName, StringComparison.OrdinalIgnoreCase))
                    continue;

                var start = Offset() - 1;
                int end;
                if (reader.IsEmptyElement)
                {
                    // The last quoted value can itself contain "/>".
                    reader.MoveToAttribute(reader.AttributeCount - 1);
                    var quote = xml.IndexOfAny(['"', '\''], Offset());
                    end = xml.IndexOf('>', xml.IndexOf(xml[quote], quote + 1) + 1);
                    reader.MoveToElement();
                }
                else
                {
                    reader.ReadSubtree().Close();
                    end = xml.IndexOf('>', Offset());
                }

                matches.Add((start, end + 1));
            }
        }
        catch (XmlException)
        {
            return [];
        }

        return matches;
    }

    /// <summary>
    /// Adds a <c>&lt;ProjectReference Include="<paramref name="relativeReference"/>" /&gt;</c> in
    /// a new <c>ItemGroup</c> immediately before the closing <c>&lt;/Project&gt;</c> tag. Callers
    /// must have already verified the reference is not present (<see cref="HasReferenceTo"/>) and
    /// that the content contains a closing <c>&lt;/Project&gt;</c> tag.
    /// </summary>
    public static string AddReference(string csprojContent, string relativeReference)
    {
        var itemGroup =
            "  <ItemGroup>\n" +
            $"    <ProjectReference Include=\"{relativeReference}\" />\n" +
            "  </ItemGroup>\n\n";

        return csprojContent.Replace("</Project>", itemGroup + "</Project>");
    }

    /// <summary>
    /// Removes every <c>ProjectReference</c> to <paramref name="expectedCsprojFileName"/> by exact
    /// file name, so commented-out references and longer names ending in the same file name survive.
    /// </summary>
    public static string RemoveReference(string csprojContent, string expectedCsprojFileName, out bool removed)
    {
        var matches = ReferenceSpans(csprojContent, expectedCsprojFileName);
        removed = matches.Count > 0;
        for (var i = matches.Count - 1; i >= 0; i--)
        {
            var (start, end) = matches[i];
            var lineStart = csprojContent.LastIndexOfAny(['\r', '\n'], start) + 1;
            var lineEnd = csprojContent.IndexOfAny(['\r', '\n'], end);
            if (lineEnd < 0)
                lineEnd = csprojContent.Length;
            else
                lineEnd += csprojContent.AsSpan(lineEnd).StartsWith("\r\n", StringComparison.Ordinal) ? 2 : 1;
            if (csprojContent.AsSpan(lineStart, start - lineStart).IsWhiteSpace()
                && csprojContent.AsSpan(end, lineEnd - end).IsWhiteSpace())
            {
                start = lineStart;
                end = lineEnd;
            }

            csprojContent = csprojContent.Remove(start, end - start);
        }

        return csprojContent;
    }

    /// <summary>
    /// Extracts the final path segment, treating both <c>/</c> and <c>\</c> as separators so the
    /// comparison is correct regardless of the OS the CLI runs on.
    /// </summary>
    public static string FileNameOf(string path)
    {
        var normalized = path.Replace('\\', '/');
        var lastSlash = normalized.LastIndexOf('/');
        return lastSlash >= 0 ? normalized[(lastSlash + 1)..] : normalized;
    }
}
