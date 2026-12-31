using System.Text;

// The rows of a sheet are written without an XDocument (see SheetReader), and have to come out as
// XDocument would write them. A conversion that reports its changes still loads the whole sheet, so
// each test compares the two.
public class SheetReaderTests
{
    const string main = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    const string strict = "http://purl.oclc.org/ooxml/spreadsheetml/main";
    const string declaration = """<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""";

    enum Rows
    {
        Streamed,
        // Something in the root or the declaration leaves the rows in the document
        InDocument,
        // Something in the rows makes the caller load the sheet again
        NotSupported
    }

    [Test]
    [Arguments("""<row r="1" x14ac:dyDescent="0.25"><c r="A1" t="s"><v>0</v></c><c r="B1"/></row>""")]
    [Arguments("")]
    [Arguments("\n  ")]
    [Arguments("\n  <row r=\"1\">\n    <c r=\"A1\">\n <v> </v>\n</c>\n  </row>\n<row> </row>")]
    [Arguments("""<row><c><is><r><t> </t></r><r><t xml:space="preserve"> a </t></r></is></c></row>""")]
    [Arguments("<row>\u00a0<c/>\u2003</row><row>a <c/> b <c/> </row><row> <c/>&#32;&#10;</row>")]
    [Arguments("<row><c><is><t>a\nb\r\nc&#13;d&#10;e&#9;f</t></is></c></row><row s=\"a&#10;b&#13;c&#9;d\" t=\"x\ny\"/>")]
    [Arguments("""<row s="&quot;&lt;&amp;'&gt;"><c><f>A1&lt;B1&amp;"x'&gt;]]&gt;</f><v>&#x1F600;é</v></c></row>""")]
    [Arguments("""<row xml:space="preserve"> <c/> <c xml:space="default"> <v/> </c></row>""")]
    [Arguments("""<row> <c xml:space="preserve"/></row>""")]
    [Arguments("""<row><c><extLst><ext uri="a"><x14ac:z x14ac:b="1"/></ext></extLst></c></row>""")]
    [Arguments("<row><sheetData><c/></sheetData></row>")]
    public Task Streamed(string rows) =>
        AssertSame(Sheet(rows), Rows.Streamed);

    [Test]
    [Arguments("<row><!-- comment --><c/></row>")]
    [Arguments("<row><c><v><![CDATA[1<2]]></v></c></row>")]
    [Arguments("<row><?target data?></row>")]
    [Arguments("""<row xmlns:q="http://q" q:a="1"><q:c/></row>""")]
    [Arguments($"""<row xmlns="{main}"><c/></row>""")]
    [Arguments("""<row xmlns=""/>""")]
    [Arguments("""<row><c r:id="rId1"/></row>""")]
    public Task NotSupportedInRows(string rows) =>
        AssertSame(Sheet(rows), Rows.NotSupported);

    [Test]
    public Task PreservedSpaceOfTheRoot() =>
        AssertSame(Sheet("\n<row>\n <c> </c> </row>", " xml:space=\"preserve\""), Rows.Streamed);

    // The namespace of the spreadsheet is written without its prefix, in the rows as well
    [Test]
    public async Task Prefixed()
    {
        var sheet = $"""<x:worksheet xmlns:x="{main}"><x:sheetData><x:row r="1"><x:c/></x:row></x:sheetData></x:worksheet>""";
        await AssertSame(sheet, Rows.Streamed);
        await Assert.That(ReadSheet(DeterministicPackage.Convert(BuildZip(sheet))))
            .EndsWith($"""<worksheet xmlns="{main}"><sheetData><row r="1"><c /></row></sheetData></worksheet>""");
    }

    // Any other keeps it
    [Test]
    public async Task PrefixedStrict()
    {
        var sheet = $"""<x:worksheet xmlns:x="{strict}"><x:sheetData><x:row><x:c/></x:row></x:sheetData></x:worksheet>""";
        await AssertSame(sheet, Rows.Streamed);
        await Assert.That(ReadSheet(DeterministicPackage.Convert(BuildZip(sheet))))
            .EndsWith("<x:sheetData><x:row><x:c /></x:row></x:sheetData></x:worksheet>");
    }

    [Test]
    public Task PrefixedAttribute() =>
        AssertSame($"""<x:worksheet xmlns:x="{main}"><x:sheetData><x:row x:r="1"/></x:sheetData></x:worksheet>""", Rows.NotSupported);

    // XDocument picks one of them
    [Test]
    public Task NamespaceWithTwoPrefixes() =>
        AssertSame($"""<x:worksheet xmlns:x="{main}" xmlns="{main}"><sheetData><x:row/><row/></sheetData></x:worksheet>""", Rows.InDocument);

    [Test]
    public Task AttributeOnSheetData() =>
        AssertSame(Sheet("<row/>").Replace("<sheetData>", "<sheetData a=\"1\">"), Rows.InDocument);

    // XDocument writes the encoding of the declaration
    [Test]
    public Task OtherEncoding() =>
        AssertSame(
            Sheet("<row><c>é</c></row>").Replace("UTF-8", "utf-16"),
            Rows.InDocument,
            Encoding.Unicode);

    // The place of the rows is found by the empty element, which a comment can have as well
    [Test]
    public Task CommentThatLooksLikeTheEmptyRows() =>
        AssertSame(Sheet("<row/>", before: "<!--<sheetData></sheetData>-->"), Rows.Streamed);

    // What is around the rows still gets to the patcher
    [Test]
    public async Task TheRestIsPatched()
    {
        var sheet = ReadSheet(DeterministicPackage.Convert(BuildZip(Sheet("<row/>"))));
        await Assert.That(sheet).DoesNotContain("xr:uid");
        await Assert.That(sheet).Contains("saltValue=\"AAAA\"");
        await Assert.That(sheet).Contains("""<hyperlink ref="A1" r:id="DeterministicId2" />""");
        await Assert.That(sheet).Contains("""<hyperlink ref="B2" r:id="DeterministicId3" />""");
    }

    [Test]
    [Arguments("<row><c></row>")]
    [Arguments("<row>&#1;</row>")]
    [Arguments("<row><undeclared:c/></row>")]
    public async Task InvalidXml(string rows)
    {
        var sheet = Sheet(rows);
        var streamed = Assert.Throws<InvalidDataException>(() => DeterministicPackage.Convert(BuildZip(sheet)));
        var whole = Assert.Throws<InvalidDataException>(() => DeterministicPackage.Convert(BuildZip(sheet), out _));
        await Assert.That(streamed.Message).IsEqualTo(whole.Message);
    }

    // Whitespace, xml:space and nesting in combinations that nobody would think of
    [Test]
    public async Task RandomRows()
    {
        for (var seed = 0; seed < 1000; seed++)
        {
            var sheet = Sheet(new RandomRows(seed).Build());
            await Assert.That(Bytes(DeterministicPackage.Convert(BuildZip(sheet))))
                .IsEquivalentTo(Bytes(DeterministicPackage.Convert(BuildZip(sheet), out _)), CollectionOrdering.Matching)
                .Because($"of seed {seed}: {sheet}");
        }
    }

    static async Task AssertSame(string sheet, Rows expected, Encoding? encoding = null)
    {
        await Assert.That(Read(sheet, encoding)).IsEqualTo(expected);

        var whole = Bytes(DeterministicPackage.Convert(BuildZip(sheet, encoding), out _));
        var streamed = DeterministicPackage.Convert(BuildZip(sheet, encoding));
        var streamedAsync = await DeterministicPackage.ConvertAsync(BuildZip(sheet, encoding));

        await Assert.That(Bytes(streamed)).IsEquivalentTo(whole, CollectionOrdering.Matching);
        await Assert.That(Bytes(streamedAsync)).IsEquivalentTo(whole, CollectionOrdering.Matching);
    }

    static Rows Read(string sheet, Encoding? encoding)
    {
        using var reader = new SheetReader(new MemoryStream(Encode(sheet, encoding)));
        try
        {
            XDocument.Load(reader, LoadOptions.PreserveWhitespace);
        }
        catch (NotSupportedInRowsException)
        {
            return Rows.NotSupported;
        }

        if (reader.HasRows)
        {
            return Rows.Streamed;
        }

        return Rows.InDocument;
    }

    static string Sheet(string rows, string attributes = "", string before = "") =>
        $$"""
          {{declaration}}
          <worksheet xmlns="{{main}}" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships" xmlns:x14ac="http://schemas.microsoft.com/office/spreadsheetml/2009/9/ac" xmlns:xr="http://schemas.microsoft.com/office/spreadsheetml/2014/revision" xr:uid="{1}"{{attributes}}>{{before}}<sheetData>{{rows}}</sheetData><sheetProtection saltValue="AAEC" sheet="1"/><hyperlinks><hyperlink ref="B2" r:id="rId3"/><hyperlink ref="A1" r:id="rId7"/></hyperlinks></worksheet>
          """;

    static byte[] Encode(string sheet, Encoding? encoding)
    {
        encoding ??= new UTF8Encoding(false);
        return [.. encoding.GetPreamble(), .. encoding.GetBytes(sheet)];
    }

    static MemoryStream BuildZip(string sheet, Encoding? encoding = null)
    {
        var stream = new MemoryStream();
        using (var archive = new Archive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            Add("xl/worksheets/sheet1.xml", Encode(sheet, encoding));
            Add(
                "xl/worksheets/_rels/sheet1.xml.rels",
                Encode(
                    """
                    <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                      <Relationship Id="rId1" Type="drawing" Target="../drawings/drawing1.xml"/>
                      <Relationship Id="rId3" Type="hyperlink" Target="http://a/" TargetMode="External"/>
                      <Relationship Id="rId7" Type="hyperlink" Target="http://a/" TargetMode="External"/>
                    </Relationships>
                    """,
                    null));

            void Add(string name, byte[] content)
            {
                using var entry = archive.CreateEntry(name).Open();
                entry.Write(content, 0, content.Length);
            }
        }

        stream.Position = 0;
        return stream;
    }

    static byte[] Bytes(MemoryStream stream)
    {
        using (stream)
        {
            return stream.ToArray();
        }
    }

    static string ReadSheet(MemoryStream package)
    {
        using var archive = new Archive(package);
        using var reader = new StreamReader(archive.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        return reader.ReadToEnd();
    }
}

class RandomRows(int seed)
{
    static string[] names = ["row", "c", "v", "t", "x14ac:q"];
    static string[] texts = [" ", "\n", "\r\n  ", "a", " a ", "&lt;", "\u00a0", "1.5", "é", "&#13;", "&#10;"];

    Random random = new(seed);
    StringBuilder builder = new();

    public string Build()
    {
        AddContent(0);
        AddContent(0);
        return builder.ToString();
    }

    void AddContent(int depth)
    {
        for (var count = random.Next(4); count > 0; count--)
        {
            if (depth > 4 ||
                random.Next(2) == 0)
            {
                builder.Append(Pick(texts));
            }
            else
            {
                AddElement(depth);
            }
        }
    }

    void AddElement(int depth)
    {
        var name = Pick(names);
        builder.Append($"<{name}");
        if (random.Next(3) == 0)
        {
            builder.Append(" x14ac:d=\"&#10; 1\"");
        }

        if (random.Next(8) == 0)
        {
            builder.Append($" xml:space=\"{Pick(["preserve", "default"])}\"");
        }

        if (random.Next(4) == 0)
        {
            builder.Append("/>");
            return;
        }

        builder.Append('>');
        AddContent(depth + 1);
        builder.Append($"</{name}>");
    }

    string Pick(string[] values) =>
        values[random.Next(values.Length)];
}
