using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

// ---------------------------------------------------------------------------
// Known GPX namespace URIs – both versions are normalised to GPX 1.1 on output
// ---------------------------------------------------------------------------
const string Gpx11 = "http://www.topografix.com/GPX/1/1";
const string Gpx10 = "http://www.topografix.com/GPX/1/0";
const string XsiNs = "http://www.w3.org/2001/XMLSchema-instance";

XNamespace ns = Gpx11;

// ---------------------------------------------------------------------------
// Parse command-line arguments
// ---------------------------------------------------------------------------
var inputFiles = new List<string>();
string? outputFile = null;
string? customTitle = null;
bool multiTrack = false;   // default: single-track (Garmin-compatible)

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "-o":
        case "--output":
            if (i + 1 < args.Length)
                outputFile = args[++i];
            else
            {
                Console.Error.WriteLine("Error: -o / --output requires a file path.");
                return 1;
            }
            break;

        case "-t":
        case "--title":
            if (i + 1 < args.Length)
                customTitle = args[++i];
            else
            {
                Console.Error.WriteLine("Error: -t / --title requires a value.");
                return 1;
            }
            break;

        case "--multi-track":
            multiTrack = true;
            break;

        case "--single-track":
            multiTrack = false;   // explicit (already the default)
            break;

        case "-h":
        case "--help":
            PrintHelp();
            return 0;

        default:
            if (args[i].StartsWith('-'))
            {
                Console.Error.WriteLine($"Error: Unknown option '{args[i]}'.");
                PrintHelp();
                return 1;
            }
            // Expand wildcards so the app works in PowerShell (which doesn't
            // glob for you) as well as in bash (which does).
            if (args[i].Contains('*') || args[i].Contains('?'))
            {
                string dir = Path.GetDirectoryName(args[i]) is { Length: > 0 } d ? d : ".";
                string pattern = Path.GetFileName(args[i]);
                var matches = Directory.GetFiles(dir, pattern).OrderBy(f => f);
                inputFiles.AddRange(matches);
            }
            else
            {
                inputFiles.Add(args[i]);
            }
            break;
    }
}

if (inputFiles.Count == 0)
{
    Console.Error.WriteLine("Error: No input files specified.");
    PrintHelp();
    return 1;
}

if (inputFiles.Count == 1)
    Console.WriteLine("Warning: Only one file specified; the output will be a normalised copy.");

outputFile ??= "merged.gpx";

// ---------------------------------------------------------------------------
// Validate inputs
// ---------------------------------------------------------------------------
var missing = inputFiles.Where(f => !File.Exists(f)).ToList();
if (missing.Count > 0)
{
    foreach (var f in missing)
        Console.Error.WriteLine($"Error: File not found: {f}");
    return 1;
}

string absOutput = Path.GetFullPath(outputFile);
var collisions = inputFiles
    .Where(f => string.Equals(Path.GetFullPath(f), absOutput, StringComparison.OrdinalIgnoreCase))
    .ToList();
if (collisions.Count > 0)
{
    Console.Error.WriteLine($"Error: Output file '{outputFile}' is the same as one of the input files.");
    return 1;
}

// ---------------------------------------------------------------------------
// Load all GPX documents
// ---------------------------------------------------------------------------
var docs = new List<(string Path, XDocument Doc)>();

foreach (var file in inputFiles)
{
    try
    {
        Console.WriteLine($"  Loading: {file}");
        docs.Add((file, XDocument.Load(file, LoadOptions.PreserveWhitespace)));
    }
    catch (XmlException ex)
    {
        Console.Error.WriteLine($"Error: '{file}' is not valid XML — {ex.Message}");
        return 1;
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"Error reading '{file}': {ex.Message}");
        return 1;
    }
}

// ---------------------------------------------------------------------------
// Collect extension namespace declarations (Garmin TrackPointExtension, etc.)
// ---------------------------------------------------------------------------
var knownGpxNamespaces = new HashSet<string> { Gpx11, Gpx10 };
var extraNamespaces = new Dictionary<string, string>(); // prefix -> URI

foreach (var (_, doc) in docs)
{
    if (doc.Root is null) continue;
    foreach (var attr in doc.Root.Attributes())
    {
        if (!attr.IsNamespaceDeclaration) continue;
        string prefix = attr.Name.LocalName;
        string uri = attr.Value;
        if (knownGpxNamespaces.Contains(uri) || uri == XsiNs || prefix == "xmlns") continue;
        if (!extraNamespaces.ContainsKey(prefix))
            extraNamespaces[prefix] = uri;
    }
}

// ---------------------------------------------------------------------------
// Build merged root <gpx>
// ---------------------------------------------------------------------------
var rootAttrs = new List<object>
{
    new XAttribute("version", "1.1"),
    new XAttribute("creator", "GpxMerge"),
    new XAttribute(XNamespace.Xmlns + "xsi", XsiNs),
};

var schemaLocParts = new List<string>
{
    Gpx11,
    "http://www.topografix.com/GPX/1/1/gpx.xsd"
};

var knownSchemas = new Dictionary<string, string>(StringComparer.Ordinal)
{
    ["http://www.garmin.com/xmlschemas/GpxExtensions/v3"] =
        "http://www.garmin.com/xmlschemas/GpxExtensions/v3/GpxExtensionsv3.xsd",
    ["http://www.garmin.com/xmlschemas/TrackPointExtension/v1"] =
        "http://www.garmin.com/xmlschemas/TrackPointExtension/v1/TrackPointExtensionv1.xsd",
    ["http://www.garmin.com/xmlschemas/TrackPointExtension/v2"] =
        "http://www.garmin.com/xmlschemas/TrackPointExtension/v2/TrackPointExtensionv2.xsd",
};

foreach (var (prefix, uri) in extraNamespaces)
{
    rootAttrs.Add(new XAttribute(XNamespace.Xmlns + prefix, uri));
    if (knownSchemas.TryGetValue(uri, out string? schemaUri))
    {
        schemaLocParts.Add(uri);
        schemaLocParts.Add(schemaUri);
    }
}

rootAttrs.Add(new XAttribute(XName.Get("schemaLocation", XsiNs), string.Join(" ", schemaLocParts)));

var root = new XElement(ns + "gpx", rootAttrs);

// ---------------------------------------------------------------------------
// <metadata>
// ---------------------------------------------------------------------------
string mergedName = customTitle
    ?? (docs.Count == 1
        ? (GetFirstText(docs[0].Doc.Root, "metadata", "name")
           ?? Path.GetFileNameWithoutExtension(docs[0].Path))
        : $"Merged ({docs.Count} files)");

string mergedDesc = $"Merged from: {string.Join(", ", inputFiles.Select(Path.GetFileName))}";

root.Add(new XElement(ns + "metadata",
    new XElement(ns + "name", mergedName),
    new XElement(ns + "desc", mergedDesc),
    new XElement(ns + "time", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"))));

// ---------------------------------------------------------------------------
// <wpt> and <rte> — collected from all files as-is
// ---------------------------------------------------------------------------
foreach (var (_, doc) in docs)
    foreach (var wpt in ChildrenByLocalName(doc.Root, "wpt"))
        root.Add(NormalizeElement(wpt, ns, knownGpxNamespaces));

foreach (var (_, doc) in docs)
    foreach (var rte in ChildrenByLocalName(doc.Root, "rte"))
        root.Add(NormalizeElement(rte, ns, knownGpxNamespaces));

// ---------------------------------------------------------------------------
// <trk> — merge strategy
// ---------------------------------------------------------------------------
if (multiTrack)
{
    // Keep each file's <trk> elements intact
    foreach (var (_, doc) in docs)
        foreach (var trk in ChildrenByLocalName(doc.Root, "trk"))
            root.Add(NormalizeElement(trk, ns, knownGpxNamespaces));
}
else
{
    // Default (Garmin course-compatible): ONE <trk> with ONE <trkseg>.
    // Garmin Connect only reads the first <trkseg>, so all track points from
    // all files are flattened into a single segment in source-file order.
    // Timestamps are resequenced when files share the same time window.
    var mergedTrk = new XElement(ns + "trk",
        new XElement(ns + "name", mergedName));
    var mergedSeg = new XElement(ns + "trkseg");

    DateTime? runningEnd = null;
    bool anyResequenced = false;

    for (int i = 0; i < docs.Count; i++)
    {
        var (_, doc) = docs[i];
        var (fileFirst, fileLast) = GetTrkPtTimeRange(doc);

        TimeSpan offset = TimeSpan.Zero;
        if (fileFirst.HasValue && fileLast.HasValue)
        {
            if (runningEnd.HasValue && fileFirst.Value <= runningEnd.Value)
            {
                offset = runningEnd.Value.AddMinutes(1) - fileFirst.Value;
                anyResequenced = true;
            }
            runningEnd = fileLast.Value + offset;
        }

        foreach (var trk in ChildrenByLocalName(doc.Root, "trk"))
            foreach (var seg in ChildrenByLocalName(trk, "trkseg"))
                foreach (var pt in ChildrenByLocalName(seg, "trkpt"))
                {
                    var normalised = NormalizeElement(pt, ns, knownGpxNamespaces);
                    if (offset != TimeSpan.Zero)
                        normalised = ApplyTimeOffset(normalised, offset);
                    mergedSeg.Add(normalised);
                }
    }

    mergedTrk.Add(mergedSeg);
    root.Add(mergedTrk);

    if (anyResequenced)
        Console.WriteLine("  Note: overlapping timestamps were resequenced.");
}

// ---------------------------------------------------------------------------
// Save
// ---------------------------------------------------------------------------
var outputDoc = new XDocument(new XDeclaration("1.0", "UTF-8", null), root);

try
{
    string? dir = Path.GetDirectoryName(absOutput);
    if (!string.IsNullOrEmpty(dir))
        Directory.CreateDirectory(dir);

    var settings = new XmlWriterSettings
    {
        Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
        Indent = true,
        IndentChars = "  ",
        NewLineOnAttributes = false,
    };

    using var writer = XmlWriter.Create(absOutput, settings);
    outputDoc.Save(writer);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"Error saving '{outputFile}': {ex.Message}");
    return 1;
}

// ---------------------------------------------------------------------------
// Summary
// ---------------------------------------------------------------------------
int totalTracks   = root.Elements().Count(e => e.Name.LocalName == "trk");
int totalSegments = root.Descendants().Count(e => e.Name.LocalName == "trkseg");
int totalPoints   = root.Descendants().Count(e => e.Name.LocalName == "trkpt");
int totalWpts     = root.Elements().Count(e => e.Name.LocalName == "wpt");
int totalRtes     = root.Elements().Count(e => e.Name.LocalName == "rte");

Console.WriteLine();
Console.WriteLine($"Saved: {outputFile}");
Console.WriteLine($"  Source files : {docs.Count}");
Console.WriteLine($"  Tracks       : {totalTracks}");
Console.WriteLine($"  Segments     : {totalSegments}");
Console.WriteLine($"  Track points : {totalPoints}");
if (totalWpts > 0) Console.WriteLine($"  Waypoints    : {totalWpts}");
if (totalRtes > 0) Console.WriteLine($"  Routes       : {totalRtes}");

return 0;

// ===========================================================================
// Helper methods
// ===========================================================================

/// <summary>Direct children of <paramref name="parent"/> matching <paramref name="localName"/>.</summary>
static IEnumerable<XElement> ChildrenByLocalName(XElement? parent, string localName)
    => parent?.Elements().Where(e => e.Name.LocalName == localName)
       ?? Enumerable.Empty<XElement>();

/// <summary>
/// Recursively clone <paramref name="element"/>, remapping GPX namespace URIs to
/// <paramref name="targetNs"/> and stripping redundant namespace declarations.
/// Non-GPX extension namespaces (Garmin, etc.) are preserved verbatim.
/// </summary>
static XElement NormalizeElement(XElement element, XNamespace targetNs, HashSet<string> gpxNs)
{
    XName newName = gpxNs.Contains(element.Name.NamespaceName)
        ? targetNs + element.Name.LocalName
        : element.Name;

    return new XElement(
        newName,
        element.Attributes().Where(a => !a.IsNamespaceDeclaration),
        element.Nodes().Select(n => n is XElement child ? NormalizeElement(child, targetNs, gpxNs) : n));
}

/// <summary>
/// Returns the first and last UTC <see cref="DateTime"/> found in any
/// &lt;time&gt; child of any &lt;trkpt&gt; element in <paramref name="doc"/>.
/// </summary>
static (DateTime? First, DateTime? Last) GetTrkPtTimeRange(XDocument doc)
{
    var times = doc.Descendants()
        .Where(e => e.Name.LocalName == "trkpt")
        .SelectMany(pt => pt.Elements().Where(e => e.Name.LocalName == "time"))
        .Select(e => ParseGpxTime(e.Value))
        .Where(dt => dt.HasValue)
        .Select(dt => dt!.Value)
        .OrderBy(dt => dt)
        .ToList();

    return times.Count > 0 ? (times[0], times[^1]) : (null, null);
}

/// <summary>
/// Recursively clone <paramref name="element"/>, shifting every &lt;time&gt;
/// value by <paramref name="offset"/>. Applied only inside &lt;trkseg&gt; so
/// waypoint times are unaffected.
/// </summary>
static XElement ApplyTimeOffset(XElement element, TimeSpan offset)
{
    if (element.Name.LocalName == "time")
    {
        var dt = ParseGpxTime(element.Value);
        if (dt.HasValue)
            return new XElement(element.Name, (dt.Value + offset).ToString("yyyy-MM-ddTHH:mm:ssZ"));
    }

    return new XElement(
        element.Name,
        element.Attributes().Where(a => !a.IsNamespaceDeclaration),
        element.Nodes().Select(n => n is XElement child ? ApplyTimeOffset(child, offset) : n));
}

/// <summary>Parse an ISO 8601 UTC timestamp as used in GPX files.</summary>
static DateTime? ParseGpxTime(string? value)
{
    if (string.IsNullOrWhiteSpace(value)) return null;

    string[] formats =
    [
        "yyyy-MM-ddTHH:mm:ssZ",
        "yyyy-MM-ddTHH:mm:ss.fffZ",
        "yyyy-MM-ddTHH:mm:ss.ffZ",
        "yyyy-MM-ddTHH:mm:ss.fZ",
        "yyyy-MM-ddTHH:mm:sszzz",
    ];

    return DateTime.TryParseExact(value.Trim(), formats,
        CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
        out var dt)
        ? dt
        : null;
}

/// <summary>Follow a path of local element names and return the text content.</summary>
static string? GetFirstText(XElement? root, params string[] path)
{
    XElement? current = root;
    foreach (string name in path)
    {
        current = current?.Elements().FirstOrDefault(e => e.Name.LocalName == name);
        if (current is null) return null;
    }
    return current?.Value is { Length: > 0 } v ? v : null;
}

static void PrintHelp()
{
    Console.WriteLine("""
        GpxMerge — Combine multiple GPX files into one Garmin-compatible file.

        Usage:
          gpxmerge <file1.gpx> <file2.gpx> [more files ...] [options]

        Options:
          -o, --output <file>   Output file path  (default: merged.gpx)
          -t, --title <name>    Custom title for the merged track
          --multi-track         Keep each file as a separate <trk> element
                                (not recommended for Garmin Connect import)
          -h, --help            Show this help

        Default behaviour (Garmin course-compatible):
          All track points are merged into one <trk> / one <trkseg>.
          Garmin Connect only reads the first <trkseg>, so flattening
          everything into one segment is required to show all routes.
          Overlapping timestamps are resequenced automatically.

        Examples:
          gpxmerge run1.gpx run2.gpx
          gpxmerge *.gpx -o combined.gpx
          gpxmerge a.gpx b.gpx c.gpx -o trip.gpx

        Notes:
          • GPX 1.0 files are automatically upgraded to GPX 1.1.
          • Garmin extension namespaces (TrackPointExtension, etc.) are preserved.
          • Element order follows the GPX 1.1 schema: metadata → wpt → rte → trk.
        """);
}
