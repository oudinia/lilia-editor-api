using System.IO.Compression;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Lilia.Research.TexIr;

// Launch-bot #318 (8 Dec 2026): the package, laid out like an OOXML file so any tool can open it as a zip:
//   [Content_Types].xml          the parts' media types
//   _rels/.rels                  → tex/document.xml
//   tex/document.xml             the body: raw TeX spans and references to title-block elements, in source order
//   tex/_rels/document.xml.rels  → title.xml (and source.bin for a file kept whole)
//   tex/title.xml                the title block: each element's syntax tree (command, [optional], {argument}, people)
// Concatenating document.xml's spans and the referenced elements in order gives the .tex back byte for byte. Text
// that XML can't hold as characters (form feeds, NUL…) is stored as base64. The zip is deterministic: the same
// source always gives the same bytes. Reading checks the package against its own text and refuses one that disagrees.
public static class TexIrPackage
{
    public static readonly XNamespace Ns = "urn:lilia:texir:2026";
    private static readonly XNamespace RelsNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace TypesNs = "http://schemas.openxmlformats.org/package/2006/content-types";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private const string DocumentRel = "urn:lilia:texir:2026/document";
    private const string TitleRel = "urn:lilia:texir:2026/title-block";
    private const string SourceRel = "urn:lilia:texir:2026/opaque-source";
    private static readonly DateTimeOffset Stamp = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public static byte[] Write(TexIrDocument document)
    {
        var parts = new List<(string Path, byte[] Bytes)>();
        var documentRels = new List<(string Id, string Type, string Target)>();

        var root = new XElement(Ns + "document",
            new XAttribute(XNamespace.Xmlns + "r", R),
            new XAttribute("bom", document.HasBom ? "true" : "false"));
        if (document.IsOpaque)
        {
            root.Add(new XAttribute("opaque", document.OpaqueReason!));
            documentRels.Add(("rIdSource", SourceRel, "source.bin"));
            root.Add(new XElement(Ns + "source", new XAttribute(R + "id", "rIdSource")));
            parts.Add(("tex/source.bin", document.OpaqueBytes!));
        }
        else
        {
            if (document.DocumentClass is { } cls) root.Add(new XAttribute("class", cls));
            var body = new XElement(Ns + "body");
            foreach (var part in document.Body)
            {
                body.Add(part.Raw is { } raw
                    ? TextElement("raw", raw)
                    : new XElement(Ns + "ref", new XAttribute(R + "id", "rIdTitle"), new XAttribute("element", part.Element!.Id)));
            }
            root.Add(body);

            var titleBlock = new XElement(Ns + "titleBlock", new XAttribute(XNamespace.Xmlns + "r", R));
            foreach (var element in document.Elements)
            {
                var xml = ToXml(element.Cst);
                xml.Name = Ns + "element";
                xml.Add(new XAttribute("id", element.Id), new XAttribute("command", element.Command),
                    new XAttribute("line", element.StartLine));
                titleBlock.Add(xml);
            }
            documentRels.Add(("rIdTitle", TitleRel, "title.xml"));
            parts.Add(("tex/title.xml", XmlBytes(titleBlock)));
        }
        parts.Insert(0, ("tex/document.xml", XmlBytes(root)));
        parts.Add(("tex/_rels/document.xml.rels", XmlBytes(Relationships(documentRels))));
        parts.Insert(0, ("_rels/.rels", XmlBytes(Relationships([("rIdDocument", DocumentRel, "tex/document.xml")]))));
        parts.Insert(0, ("[Content_Types].xml", XmlBytes(ContentTypes(document.IsOpaque))));

        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, bytes) in parts)
            {
                var entry = zip.CreateEntry(path, CompressionLevel.Optimal);
                entry.LastWriteTime = Stamp;
                using var entryStream = entry.Open();
                entryStream.Write(bytes);
            }
        }
        return stream.ToArray();
    }

    public static TexIrDocument Read(byte[] package)
    {
        using var zip = new ZipArchive(new MemoryStream(package), ZipArchiveMode.Read);
        var root = LoadXml(zip, "tex/document.xml").Root ?? throw new InvalidDataException("tex/document.xml is empty.");
        var hasBom = (string?)root.Attribute("bom") == "true";

        if (root.Attribute("opaque") is { } opaque)
        {
            var entry = zip.GetEntry("tex/source.bin") ?? throw new InvalidDataException("tex/source.bin is missing.");
            using var s = entry.Open();
            using var copy = new MemoryStream();
            s.CopyTo(copy);
            return TexIrDocument.FromOpaque(copy.ToArray(), opaque.Value);
        }

        var elements = (LoadXml(zip, "tex/title.xml").Root ?? throw new InvalidDataException("tex/title.xml is empty."))
            .Elements(Ns + "element")
            .ToDictionary(e => (string)e.Attribute("id")!, e => e);
        var text = new StringBuilder();
        var body = root.Element(Ns + "body") ?? throw new InvalidDataException("tex/document.xml has no body.");
        foreach (var part in body.Elements())
        {
            if (part.Name == Ns + "raw")
            {
                text.Append(ReadText(part));
            }
            else if (part.Name == Ns + "ref")
            {
                var id = (string?)part.Attribute("element") ?? throw new InvalidDataException("A reference has no element.");
                if (!elements.TryGetValue(id, out var element)) throw new InvalidDataException($"Element {id} isn't in title.xml.");
                text.Append(FromXml(element).Source);
            }
        }

        // The package's own text, read again, must give the same elements: otherwise it was edited inconsistently.
        var document = TexIrDocument.FromText(text.ToString(), hasBom);
        var stored = elements.Values.Select(e => ((string)e.Attribute("command")!, FromXml(e).Source));
        var reread = document.Elements.Select(e => (e.Command, e.Cst.Source));
        if (!stored.SequenceEqual(reread))
        {
            throw new InvalidDataException("title.xml doesn't match the document's own text; the package was changed inconsistently.");
        }
        return document;
    }

    // ---- syntax tree ↔ XML ---------------------------------------------------------------------------------------

    private static XElement ToXml(Node node) =>
        node.IsLeaf ? TextElement(node.Kind, node.Text!) : new XElement(Ns + node.Kind, node.Children.Select(ToXml));

    private static Node FromXml(XElement element)
    {
        var children = element.Elements().ToList();
        if (children.Count == 0) return Node.Leaf(element.Name.LocalName, ReadText(element));
        return Node.Group(element.Name.LocalName, children.Select(FromXml));
    }

    private static XElement TextElement(string kind, string text)
    {
        if (IsXmlSafe(text)) return new XElement(Ns + kind, text);
        return new XElement(Ns + kind, new XAttribute("enc", "base64"), Convert.ToBase64String(Encoding.UTF8.GetBytes(text)));
    }

    private static string ReadText(XElement element) =>
        (string?)element.Attribute("enc") == "base64"
            ? Encoding.UTF8.GetString(Convert.FromBase64String(element.Value))
            : element.Value;

    private static bool IsXmlSafe(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (char.IsHighSurrogate(text[i]) && i + 1 < text.Length && XmlConvert.IsXmlSurrogatePair(text[i + 1], text[i]))
            {
                i++;
                continue;
            }
            if (!XmlConvert.IsXmlChar(text[i])) return false;
        }
        return true;
    }

    // ---- package plumbing ----------------------------------------------------------------------------------------

    private static XElement Relationships(IEnumerable<(string Id, string Type, string Target)> rels) =>
        new(RelsNs + "Relationships", rels.Select(r => new XElement(RelsNs + "Relationship",
            new XAttribute("Id", r.Id), new XAttribute("Type", r.Type), new XAttribute("Target", r.Target))));

    private static XElement ContentTypes(bool opaque)
    {
        var types = new XElement(TypesNs + "Types",
            new XElement(TypesNs + "Default", new XAttribute("Extension", "rels"),
                new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(TypesNs + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            new XElement(TypesNs + "Override", new XAttribute("PartName", "/tex/document.xml"),
                new XAttribute("ContentType", "application/vnd.lilia.texir.document+xml")));
        types.Add(opaque
            ? new XElement(TypesNs + "Override", new XAttribute("PartName", "/tex/source.bin"),
                new XAttribute("ContentType", "application/x-tex"))
            : new XElement(TypesNs + "Override", new XAttribute("PartName", "/tex/title.xml"),
                new XAttribute("ContentType", "application/vnd.lilia.texir.title-block+xml")));
        return types;
    }

    private static byte[] XmlBytes(XElement root)
    {
        // Indented for people; xml:space keeps every text node exact, and \r is written as &#xD; so it survives reading.
        root.SetAttributeValue(XNamespace.Xml + "space", "preserve");
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            IndentChars = " ",
            NewLineChars = "\n",
            NewLineHandling = NewLineHandling.Entitize,
        };
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, settings))
        {
            new XDocument(new XDeclaration("1.0", "utf-8", "yes"), root).Save(writer);
        }
        return stream.ToArray();
    }

    private static XDocument LoadXml(ZipArchive zip, string path)
    {
        var entry = zip.GetEntry(path) ?? throw new InvalidDataException($"{path} is missing.");
        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return XDocument.Load(reader, LoadOptions.PreserveWhitespace);
    }
}
