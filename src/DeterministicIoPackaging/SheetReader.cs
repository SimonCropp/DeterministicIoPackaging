using System.Xml;

// Reads a worksheet for XDocument.Load, but keeps the rows out of it: what is inside <sheetData> is
// written straight to a buffer, and the document gets an empty <sheetData></sheetData>.
//
// The rows are nearly all of a large sheet, and no patcher changes them, so building an XDocument
// for them only to save it again was most of the time of a conversion. The rest of the sheet is
// small and is what the patchers work on.
//
// The rows have to be written exactly as XDocument.Save would write them. That holds for what
// spreadsheets have in rows. Where it might not, the rows are left in the document (when the root
// element or the declaration says so), or NotSupportedInRowsException is thrown and the caller
// loads the whole sheet instead.
class SheetReader : XmlReader
{
    const string spreadsheetNamespace = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    const string xmlnsNamespace = "http://www.w3.org/2000/xmlns/";
    const string xmlNamespace = "http://www.w3.org/XML/1998/namespace";

    XmlReader inner;
    // Namespace to the prefix it is written with. Null when the rows are not taken out.
    Dictionary<string, string>? prefixes;
    string rootNamespace = "";
    bool encodingIsUtf8 = true;
    bool rootWasRead;
    bool atSheetData;
    // The rows are from rowsStart to rowsEnd. Null when they are left in the document
    MemoryStream? rows;
    int rowsStart;
    int rowsEnd;

    public SheetReader(Stream stream) =>
        // As XDocument.Load(stream, LoadOptions.PreserveWhitespace) reads it
        inner = Create(
            stream,
            new()
            {
                DtdProcessing = DtdProcessing.Parse,
                MaxCharactersFromEntities = 10_000_000
            });

    public bool HasRows => rows != null;

    // Puts the rows back in the document, once it was patched and saved. Null when there is no
    // telling where they go.
    public MemoryStream? InsertRows(MemoryStream saved)
    {
        if (rows == null ||
            rowsStart == rowsEnd)
        {
            return saved;
        }

        var name = Qualify(prefixes![rootNamespace], "sheetData");
        var start = Encoding.UTF8.GetBytes($"<{name}></{name}>");
        var bytes = saved.GetBuffer().AsSpan(0, (int) saved.Length);
        var index = bytes.IndexOf(start);
        // Text and attributes have no unescaped "<", but a comment can hold the same characters
        if (index == -1 ||
            bytes[(index + 1)..].IndexOf(start) != -1)
        {
            return null;
        }

        index += name.Length + 2;
        var result = new MemoryStream((int) saved.Length + rowsEnd - rowsStart);
        result.Write(saved.GetBuffer(), 0, index);
        result.Write(rows.GetBuffer(), rowsStart, rowsEnd - rowsStart);
        result.Write(saved.GetBuffer(), index, (int) saved.Length - index);
        result.Position = 0;
        return result;
    }

    static string Qualify(string prefix, string name)
    {
        if (prefix.Length == 0)
        {
            return name;
        }

        return $"{prefix}:{name}";
    }

    public override bool Read()
    {
        if (atSheetData)
        {
            atSheetData = false;
            WriteRows();
            // At the end of sheetData
            return true;
        }

        if (!inner.Read())
        {
            return false;
        }

        if (inner.NodeType == XmlNodeType.XmlDeclaration)
        {
            // XDocument.Save writes the encoding that the declaration has
            var encoding = inner.GetAttribute("encoding");
            encodingIsUtf8 = string.IsNullOrEmpty(encoding) ||
                             string.Equals(encoding, "utf-8", StringComparison.OrdinalIgnoreCase);
        }
        else if (inner.NodeType == XmlNodeType.Element)
        {
            if (!rootWasRead)
            {
                rootWasRead = true;
                ReadRoot();
            }
            else if (prefixes != null &&
                     rows == null &&
                     inner is
                     {
                         Depth: 1,
                         LocalName: "sheetData",
                         IsEmptyElement: false,
                         AttributeCount: 0
                     } &&
                     inner.NamespaceURI == rootNamespace)
            {
                atSheetData = true;
            }
        }

        return true;
    }

    void ReadRoot()
    {
        if (!encodingIsUtf8)
        {
            return;
        }

        rootNamespace = inner.NamespaceURI;
        var found = new Dictionary<string, string>();
        var hasOtherDefault = false;
        while (inner.MoveToNextAttribute())
        {
            if (inner.NamespaceURI != xmlnsNamespace)
            {
                continue;
            }

            var prefix = inner.LocalName;
            if (inner.Prefix.Length == 0)
            {
                prefix = "";
                hasOtherDefault = inner.Value != spreadsheetNamespace;
            }

            // XDocument picks one of the prefixes when a namespace has more
            if (found.ContainsKey(inner.Value))
            {
                inner.MoveToElement();
                return;
            }

            found.Add(inner.Value, prefix);
        }

        inner.MoveToElement();

        if (!found.ContainsKey(rootNamespace))
        {
            return;
        }

        if (rootNamespace == spreadsheetNamespace)
        {
            if (hasOtherDefault)
            {
                return;
            }

            // See DeterministicPackage.FixPrefixedDefaultNamespace
            found[spreadsheetNamespace] = "";
        }

        prefixes = found;
    }

    void WriteRows()
    {
        rows = new();
        using var writer = XmlWriter.Create(rows);
        // The namespaces of the root, so that they are not declared again on what uses them
        writer.WriteStartElement(prefixes![rootNamespace], "sheetData", rootNamespace);
        foreach (var pair in prefixes)
        {
            if (pair.Value.Length == 0)
            {
                writer.WriteAttributeString("xmlns", pair.Key);
            }
            else
            {
                writer.WriteAttributeString("xmlns", pair.Value, null, pair.Key);
            }
        }

        // Ends the start tag
        writer.WriteString("");
        writer.Flush();
        rowsStart = (int) rows.Length;

        CopyContent(writer);

        writer.Flush();
        rowsEnd = (int) rows.Length;
    }

    void CopyContent(XmlWriter writer)
    {
        var depth = inner.Depth;
        // The text since the last tag, and whether its element already had a child element
        string? text = null;
        var hasElements = false;
        // Of the element that has the text. At a tag it is that of the tag's own element
        var space = XmlSpace.None;
        while (inner.Read())
        {
            switch (inner.NodeType)
            {
                case XmlNodeType.Element:
                    WriteText(isBetweenElements: true);
                    WriteElement(writer);
                    // An empty element is a child that ended. The next text is after it, in its parent
                    hasElements = inner.IsEmptyElement;
                    break;
                case XmlNodeType.EndElement:
                    WriteText(hasElements);
                    if (inner.Depth == depth)
                    {
                        return;
                    }

                    writer.WriteFullEndElement();
                    hasElements = true;
                    break;
                case XmlNodeType.Text:
                case XmlNodeType.Whitespace:
                case XmlNodeType.SignificantWhitespace:
                    text += inner.Value;
                    space = inner.XmlSpace;
                    break;
                default:
                    // Comments, CDATA and processing instructions
                    throw new NotSupportedInRowsException();
            }
        }

        // See DeterministicPackage.IsFormattingWhitespace
        void WriteText(bool isBetweenElements)
        {
            if (text == null)
            {
                return;
            }

            if (!isBetweenElements ||
                space == XmlSpace.Preserve ||
                !string.IsNullOrWhiteSpace(text))
            {
                writer.WriteString(text);
            }

            text = null;
        }
    }

    void WriteElement(XmlWriter writer)
    {
        writer.WriteStartElement(PrefixOf(inner.NamespaceURI), inner.LocalName, inner.NamespaceURI);
        if (inner.MoveToFirstAttribute())
        {
            do
            {
                WriteAttribute(writer);
            } while (inner.MoveToNextAttribute());

            inner.MoveToElement();
        }

        if (inner.IsEmptyElement)
        {
            writer.WriteEndElement();
        }
    }

    void WriteAttribute(XmlWriter writer)
    {
        var ns = inner.NamespaceURI;
        if (ns.Length == 0)
        {
            writer.WriteAttributeString("", inner.LocalName, "", inner.Value);
            return;
        }

        if (ns == xmlNamespace)
        {
            writer.WriteAttributeString("xml", inner.LocalName, ns, inner.Value);
            return;
        }

        // An id that the patchers may have to change, or a namespace declaration, which decides the
        // prefixes that XDocument uses
        if (ns == xmlnsNamespace ||
            RelationshipRenumber.IsRelationshipId(ns, inner.LocalName))
        {
            throw new NotSupportedInRowsException();
        }

        var prefix = PrefixOf(ns);
        // An attribute without a prefix has no namespace
        if (prefix.Length == 0)
        {
            throw new NotSupportedInRowsException();
        }

        writer.WriteAttributeString(prefix, inner.LocalName, ns, inner.Value);
    }

    string PrefixOf(string ns)
    {
        if (prefixes!.TryGetValue(ns, out var prefix))
        {
            return prefix;
        }

        throw new NotSupportedInRowsException();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override int AttributeCount => inner.AttributeCount;
    public override string BaseURI => inner.BaseURI;
    public override int Depth => inner.Depth;
    public override bool EOF => inner.EOF;
    public override bool IsEmptyElement => inner.IsEmptyElement;
    public override string LocalName => inner.LocalName;
    public override string NamespaceURI => inner.NamespaceURI;
    public override XmlNameTable NameTable => inner.NameTable;
    public override XmlNodeType NodeType => inner.NodeType;
    public override string Prefix => inner.Prefix;
    public override ReadState ReadState => inner.ReadState;
    public override string Value => inner.Value;
    public override string GetAttribute(int i) => inner.GetAttribute(i);
    public override string? GetAttribute(string name) => inner.GetAttribute(name);
    public override string? GetAttribute(string name, string? namespaceURI) => inner.GetAttribute(name, namespaceURI);
    public override string? LookupNamespace(string prefix) => inner.LookupNamespace(prefix);
    public override bool MoveToAttribute(string name) => inner.MoveToAttribute(name);
    public override bool MoveToAttribute(string name, string? ns) => inner.MoveToAttribute(name, ns);
    public override bool MoveToElement() => inner.MoveToElement();
    public override bool MoveToFirstAttribute() => inner.MoveToFirstAttribute();
    public override bool MoveToNextAttribute() => inner.MoveToNextAttribute();
    public override bool ReadAttributeValue() => inner.ReadAttributeValue();
    public override void ResolveEntity() => inner.ResolveEntity();
}

class NotSupportedInRowsException : Exception;
