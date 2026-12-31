namespace DeterministicIoPackaging;

public static partial class DeterministicPackage
{
    public static DateTime StableDate { get; } = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    public static DateTimeOffset StableDateOffset { get; } = new(StableDate);

    static PatcherSet CreatePatchers(IReadOnlyCollection<string> partNames)
    {
        var workbookRelsPatcher = new WorkbookRelationshipPatcher();
        var documentRelsPatcher = new DocumentRelationshipPatcher();
        var sheetRelsPatcher = new SheetRelationshipPatcher();
        var wordPartRelsPatcher = new WordPartRelationshipPatcher();
        var pptxRelsPatcher = new PptxRelationshipPatcher();
        var wordIdNumbering = new WordIdNumbering();
        IReadOnlyList<IPatcher> patchers =
        [
            new ContentTypesPatcher(partNames),
            new RelationshipPatcher(),
            sheetRelsPatcher,
            new SheetPatcher(sheetRelsPatcher),
            workbookRelsPatcher,
            new WorkbookPatcher(workbookRelsPatcher),
            new CorePatcher(),
            new CustomPropertiesPatcher(),
            documentRelsPatcher,
            new DocumentPatcher(documentRelsPatcher, wordIdNumbering),
            wordPartRelsPatcher,
            new WordPartPatcher(wordPartRelsPatcher, wordIdNumbering),
            pptxRelsPatcher,
            new PptxContentPatcher(pptxRelsPatcher),
            new NumberingPatcher(wordPartRelsPatcher)
        ];
        return new(patchers);
    }

    static Archive CreateArchive(Stream target) => new(target, ZipArchiveMode.Create, leaveOpen: true);

    static Archive ReadArchive(Stream source)
    {
        if (source is MemoryStream memoryStream)
        {
            memoryStream.Position = 0;
        }

        return new(source, ZipArchiveMode.Read, leaveOpen: true);
    }

    // A content part's relationship ids are remapped from what renumbering its .rels part produced,
    // so every .rels part has to be patched before any content part. Writing in ordinal name order
    // does not ensure that: "_" sorts after upper-case letters and digits, so word/Footer1.xml came
    // before word/_rels/Footer1.xml.rels and kept ids the renumbering had replaced. So .rels parts
    // are patched up front and held until their turn to be written. They are small.
    static Dictionary<Entry, PatchedPart> PatchRelationshipParts(List<Entry> ordered, PatcherSet patchers, ChangeRecorder? recorder)
    {
        var patched = new Dictionary<Entry, PatchedPart>();
        foreach (var entry in ordered)
        {
            if (!IsRelationshipPart(entry))
            {
                continue;
            }

            var patcher = patchers.Find(entry);
            if (patcher == null)
            {
                continue;
            }

            try
            {
                using var stream = entry.Open();
                var xml = LoadXml(stream);
                var before = Snapshot(xml, recorder);
                patcher.PatchXml(xml, entry.FullName);
                patched.Add(entry, new(xml, before));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw EntryFailed(entry, exception);
            }
        }

        return patched;
    }

    /// <inheritdoc cref="PatchRelationshipParts"/>
    static async Task<Dictionary<Entry, PatchedPart>> PatchRelationshipPartsAsync(List<Entry> ordered, PatcherSet patchers, ChangeRecorder? recorder, Cancel cancel)
    {
        var patched = new Dictionary<Entry, PatchedPart>();
        foreach (var entry in ordered)
        {
            if (!IsRelationshipPart(entry))
            {
                continue;
            }

            var patcher = patchers.Find(entry);
            if (patcher == null)
            {
                continue;
            }

            try
            {
                using var stream = await entry.OpenAsync(cancel);
                var xml = await LoadXmlAsync(stream, cancel);
                var before = Snapshot(xml, recorder);
                patcher.PatchXml(xml, entry.FullName);
                patched.Add(entry, new(xml, before));
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                throw EntryFailed(entry, exception);
            }
        }

        return patched;
    }

    static bool IsRelationshipPart(Entry entry) =>
        !IsSkippedEntry(entry) &&
        entry.FullName.EndsWith(".rels", StringComparison.OrdinalIgnoreCase);

    // A part patched ahead of its turn, with its snapshot from before patching (null when no
    // report was asked for) so the change is still recorded in write order.
    record PatchedPart(XDocument Xml, string? Before);

    static void DuplicateEntry(Entry sourceEntry, Archive targetArchive, PatcherSet currentPatchers, Dictionary<Entry, PatchedPart> patchedParts, ChangeRecorder? recorder)
    {
        if (IsSkippedEntry(sourceEntry))
        {
            recorder?.Record(ConvertChangeKind.Removed, sourceEntry.FullName);
            return;
        }

        if (patchedParts.TryGetValue(sourceEntry, out var part))
        {
            using var patchedStream = CreateEntry(sourceEntry, targetArchive).Open();
            RecordIfPatched(part.Before, part.Xml, recorder, sourceEntry.FullName);
            SaveXml(part.Xml, patchedStream);
            return;
        }

        var patcher = currentPatchers.Find(sourceEntry);
        // A report compares the whole part before and after, so it needs all of it as XML
        if (patcher is SheetPatcher sheetPatcher &&
            recorder == null)
        {
            using var sheet = ConvertSheet(sourceEntry.Open, sheetPatcher, sourceEntry.FullName);
            using var sheetStream = CreateEntry(sourceEntry, targetArchive).Open();
            CopyInFixedChunks([], 0, sheet, sheetStream);
            return;
        }

        using var sourceStream = sourceEntry.Open();
        var targetEntry = CreateEntry(sourceEntry, targetArchive);
        using var targetStream = targetEntry.Open();

        if (patcher != null)
        {
            var xml = LoadXml(sourceStream);
            var before = Snapshot(xml, recorder);
            patcher.PatchXml(xml, sourceEntry.FullName);
            RecordIfPatched(before, xml, recorder, sourceEntry.FullName);
            SaveXml(xml, targetStream);
            return;
        }

        if (IsSpreadsheetXml(sourceEntry))
        {
            var xml = LoadXml(sourceStream);
            var before = Snapshot(xml, recorder);
            FixPrefixedDefaultNamespace(xml);
            RecordIfPatched(before, xml, recorder, sourceEntry.FullName);
            SaveXml(xml, targetStream);
            return;
        }

        CopyBinary(sourceStream, targetStream, sourceEntry, recorder);
    }

    // Binary entries are sniffed by content rather than trusted by name: PowerPoint sometimes saves a
    // JPEG under a .png name, and parsing that as PNG chunks reads the JFIF header as a ~1.2 GB chunk
    // length. Only an entry that is both named .png and starts with the PNG signature is normalized.
    static void CopyBinary(Stream source, Stream target, Entry entry, ChangeRecorder? recorder)
    {
        var head = new byte[headLength];
        var read = ReadUpTo(source, head, headLength);

        if (IsPngName(entry) &&
            PngNormalizer.IsPng(head, read))
        {
            NormalizePng(source, target, recorder, entry.FullName);
            return;
        }

        if (LooksLikeZip(head, read))
        {
            RecurseZip(head, read, source, target, entry.Length, recorder, entry.FullName);
            return;
        }

        CopyInFixedChunks(head, read, source, target);
    }

    // The part as loaded, serialized, so it can be compared against the part as patched. Only when a
    // report was asked for: this is pure cost for a caller that just wants the bytes.
    //
    // Deliberately the loaded tree rather than the source bytes. Load drops insignificant
    // whitespace, so a prettified input and a compact one give the same snapshot, and the comparison
    // reports only what a patcher actually did — not the reserialization every XML part gets anyway.
    static string? Snapshot(XDocument xml, ChangeRecorder? recorder)
    {
        if (recorder == null)
        {
            return null;
        }

        return xml.ToString(SaveOptions.DisableFormatting);
    }

    // Serialized comparison rather than XNode.DeepEquals, which is wrong here: DeepEquals compares
    // the attribute lists, and RelationshipRenumber rebuilds the root's children in a way that drops
    // the root's xmlns declaration attribute. The element names still carry the namespace, so the
    // declaration is re-emitted on save and the output is byte-identical — but DeepEquals reports a
    // difference, which made every .rels part of an already converted package report as patched.
    static void RecordIfPatched(string? before, XDocument after, ChangeRecorder? recorder, string entryName)
    {
        if (before == null ||
            before == after.ToString(SaveOptions.DisableFormatting))
        {
            return;
        }

        recorder!.Record(ConvertChangeKind.Patched, entryName);
    }

    // PngNormalizer streams source to target, so the only way to know whether it changed anything is
    // to buffer the output and compare. Worth it only when a report was asked for; otherwise this
    // writes straight through as it always has.
    //
    // The caller has already read and checked the 8-byte signature from sourceStream.
    static void NormalizePng(Stream sourceStream, Stream targetStream, ChangeRecorder? recorder, string entryName)
    {
        if (recorder == null)
        {
            PngNormalizer.NormalizeAfterSignature(sourceStream, targetStream);
            return;
        }

        using var before = new MemoryStream();
        before.Write(PngNormalizer.Signature, 0, PngNormalizer.Signature.Length);
        sourceStream.CopyTo(before);
        before.Position = 0;

        using var after = new MemoryStream();
        PngNormalizer.Normalize(before, after);

        RecordIfDifferent(before, after, recorder, entryName);
        after.Position = 0;
        after.CopyTo(targetStream);
    }

    static async Task DuplicateEntryAsync(Entry sourceEntry, Archive targetArchive, PatcherSet currentPatchers, Dictionary<Entry, PatchedPart> patchedParts, ChangeRecorder? recorder, Cancel cancel)
    {
        var name = sourceEntry.FullName;
        if (IsSkippedEntry(sourceEntry))
        {
            recorder?.Record(ConvertChangeKind.Removed, name);
            return;
        }

        if (patchedParts.TryGetValue(sourceEntry, out var part))
        {
            using var patchedStream = await CreateEntry(sourceEntry, targetArchive).OpenAsync(cancel);
            RecordIfPatched(part.Before, part.Xml, recorder, name);
            await SaveXml(part.Xml, patchedStream, cancel);
            return;
        }

        using var sourceStream = await sourceEntry.OpenAsync(cancel);
        var targetEntry = CreateEntry(sourceEntry, targetArchive);
        using var targetStream = await targetEntry.OpenAsync(cancel);

        var patcher = currentPatchers.Find(sourceEntry);
        if (patcher is SheetPatcher sheetPatcher &&
            recorder == null)
        {
            // Only reading the entry can wait, so that is done first. The rest is in memory
            using var buffer = new MemoryStream(InitialCapacity(sourceEntry.Length));
            await sourceStream.CopyToAsync(buffer, cancel);
            var bytes = buffer.GetBuffer();
            var length = (int) buffer.Length;
            using var sheet = ConvertSheet(() => new MemoryStream(bytes, 0, length), sheetPatcher, name);
            await CopyInFixedChunksAsync([], 0, sheet, targetStream, cancel);
            return;
        }

        if (patcher != null)
        {
            var xml = await LoadXmlAsync(sourceStream, cancel);
            var before = Snapshot(xml, recorder);
            patcher.PatchXml(xml, name);
            RecordIfPatched(before, xml, recorder, name);
            await SaveXml(xml, targetStream, cancel);
            return;
        }

        if (IsSpreadsheetXml(sourceEntry))
        {
            var xml = await LoadXmlAsync(sourceStream, cancel);
            var before = Snapshot(xml, recorder);
            FixPrefixedDefaultNamespace(xml);
            RecordIfPatched(before, xml, recorder, name);
            await SaveXml(xml, targetStream, cancel);
            return;
        }

        await CopyBinaryAsync(sourceStream, targetStream, sourceEntry, recorder, cancel);
    }

    /// <inheritdoc cref="CopyBinary"/>
    static async Task CopyBinaryAsync(Stream source, Stream target, Entry entry, ChangeRecorder? recorder, Cancel cancel)
    {
        var head = new byte[headLength];
        var read = await ReadUpToAsync(source, head, headLength, cancel);

        if (IsPngName(entry) &&
            PngNormalizer.IsPng(head, read))
        {
            await NormalizePngAsync(source, target, recorder, entry.FullName, cancel);
            return;
        }

        if (LooksLikeZip(head, read))
        {
            await RecurseZipAsync(head, read, source, target, entry.Length, recorder, entry.FullName, cancel);
            return;
        }

        await CopyInFixedChunksAsync(head, read, source, target, cancel);
    }

    // Enough for the 8-byte PNG signature, which also covers the 4-byte ZIP signatures.
    const int headLength = 8;

    static bool IsPngName(Entry entry) =>
        entry.FullName.EndsWith(".png", StringComparison.OrdinalIgnoreCase);

    /// <inheritdoc cref="NormalizePng"/>
    static async Task NormalizePngAsync(Stream sourceStream, Stream targetStream, ChangeRecorder? recorder, string entryName, Cancel cancel)
    {
        if (recorder == null)
        {
            await PngNormalizer.NormalizeAfterSignatureAsync(sourceStream, targetStream, cancel);
            return;
        }

        using var before = new MemoryStream();
        before.Write(PngNormalizer.Signature, 0, PngNormalizer.Signature.Length);
        await sourceStream.CopyToAsync(before, cancel);
        before.Position = 0;

        using var after = new MemoryStream();
        await PngNormalizer.NormalizeAsync(before, after, cancel);

        RecordIfDifferent(before, after, recorder, entryName);
        after.Position = 0;
        await after.CopyToAsync(targetStream, cancel);
    }

    // A default XDocument.Load drops every whitespace-only text node not under xml:space="preserve".
    // Word marks its runs with that attribute, but DrawingML (<a:t>) and SpreadsheetML (<t>) need not,
    // so a run holding only a space was emptied and the words either side of it joined up.
    // https://github.com/SimonCropp/Determinize/issues/22
    //
    // So load everything, then drop only what is formatting: whitespace between elements. A
    // whitespace-only text node that is an element's only child is that element's content, and
    // stays. Indentation still goes, so a prettified part and a compact one still converge.
    static XDocument LoadXml(Stream stream)
    {
        var xml = XDocument.Load(stream, LoadOptions.PreserveWhitespace);
        RemoveFormattingWhitespace(xml);
        return xml;
    }

    static async Task<XDocument> LoadXmlAsync(Stream stream, Cancel cancel)
    {
        var xml = await XDocument.LoadAsync(stream, LoadOptions.PreserveWhitespace, cancel);
        RemoveFormattingWhitespace(xml);
        return xml;
    }

    static XName xmlSpace = XNamespace.Xml + "space";

    internal static void RemoveFormattingWhitespace(XDocument xml)
    {
        var formatting = xml
            .DescendantNodes()
            .OfType<XText>()
            .Where(IsFormattingWhitespace)
            .ToList();
        foreach (var text in formatting)
        {
            text.Remove();
        }
    }

    static bool IsFormattingWhitespace(XText text)
    {
        if (text is XCData ||
            !string.IsNullOrWhiteSpace(text.Value))
        {
            return false;
        }

        var parent = text.Parent;
        // Outside the root element: nothing there is content.
        if (parent == null)
        {
            return true;
        }

        // The element's only content: real text, e.g. <a:t> </a:t>.
        if (!parent.Elements().Any())
        {
            return false;
        }

        return !IsSpacePreserved(parent);
    }

    // xml:space is inherited; the nearest declaration wins.
    static bool IsSpacePreserved(XElement element)
    {
        for (var current = element; current != null; current = current.Parent)
        {
            var attribute = current.Attribute(xmlSpace);
            if (attribute != null)
            {
                return attribute.Value == "preserve";
            }
        }

        return false;
    }

    static bool IsSpreadsheetXml(Entry entry) =>
        entry.FullName.StartsWith("xl/") &&
        entry.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase);

    // XDocument.Save and SaveAsync serialize the same bytes but hand them to the stream in
    // different-sized writes, and the deflater's output depends on the write pattern (see
    // CopyInFixedChunks). Writing straight into the entry made Convert and ConvertAsync produce
    // different archives for the same input. Serializing to a buffer first, then writing it in
    // fixed chunks, makes the compressed output a function of the content alone in both paths.
    // The serialization is in memory, so the async path does it synchronously.
    static async Task SaveXml(XDocument xml, Stream targetStream, Cancel cancel)
    {
        using var buffer = SerializeXml(xml);
        await CopyInFixedChunksAsync([], 0, buffer, targetStream, cancel);
    }

    static void SaveXml(XDocument xml, Stream targetStream)
    {
        using var buffer = SerializeXml(xml);
        CopyInFixedChunks([], 0, buffer, targetStream);
    }

    // The rows are not loaded into an XDocument, unless they have something that needs it: see
    // SheetReader. The bytes are the same either way.
    static MemoryStream ConvertSheet(Func<Stream> open, SheetPatcher patcher, string entryName)
    {
        using (var stream = open())
        {
            var streamed = ConvertSheetWithoutRows(stream, patcher, entryName);
            if (streamed != null)
            {
                return streamed;
            }
        }

        using var again = open();
        var xml = LoadXml(again);
        patcher.PatchXml(xml, entryName);
        return SerializeXml(xml);
    }

    static MemoryStream? ConvertSheetWithoutRows(Stream stream, SheetPatcher patcher, string entryName)
    {
        try
        {
            using var reader = new SheetReader(stream);
            var xml = XDocument.Load(reader, LoadOptions.PreserveWhitespace);
            RemoveFormattingWhitespace(xml);
            patcher.PatchXml(xml, entryName);
            return reader.InsertRows(SerializeXml(xml));
        }
        catch (NotSupportedInRowsException)
        {
            return null;
        }
    }

    static MemoryStream SerializeXml(XDocument xml)
    {
        var buffer = new MemoryStream();
        xml.Save(buffer, SaveOptions.DisableFormatting);
        buffer.Position = 0;
        return buffer;
    }

    // The OpenXml SDK may output spreadsheetml XML with a prefixed default namespace
    // (e.g. <x:worksheet xmlns:x="...">) instead of an unprefixed default namespace.
    // Rewrite to unprefixed form for compatibility with tools like Spreadsheet Compare.
    internal static void FixPrefixedDefaultNamespace(XDocument xml)
    {
        var root = xml.Root;
        if (root == null)
        {
            return;
        }

        var ns = root.Name.Namespace;
        if (ns.NamespaceName is not "http://schemas.openxmlformats.org/spreadsheetml/2006/main")
        {
            return;
        }

        var prefix = root.GetPrefixOfNamespace(ns);
        if (string.IsNullOrEmpty(prefix))
        {
            return;
        }

        root.Attribute(XNamespace.Xmlns + prefix)?.Remove();
    }

    static Entry CreateEntry(Entry source, Archive target)
    {
        // Use Deflate (Optimal) instead of NoCompression/Stored (method 0).
        // Some tools (e.g. Spreadsheet Compare) cannot open ZIP files with Stored entries.
        // Deflate output is deterministic within a given .NET runtime version,
        // but may differ across runtimes (e.g. net48 vs net10.0).
        var entry = target.CreateEntry(source.FullName, CompressionLevel.Optimal);
        entry.LastWriteTime = StableDateOffset;
        return entry;
    }

    // psmdcp: NuGet core-properties metadata with non-deterministic filenames
    // .signature.p7s: NuGet package signature — removed because the deterministic
    //   conversion modifies package contents, which invalidates the signature.
    //   Additionally, NuGet requires this entry to use Stored compression (method 0),
    //   which ZipArchive.CreateEntry cannot reliably produce on .NET Framework.
    static bool IsSkippedEntry(Entry entry) =>
        entry.FullName is ".signature.p7s" ||
        (entry.FullName.StartsWith("package/services/metadata/core-properties/") &&
         entry.Name.EndsWith("psmdcp"));
}
