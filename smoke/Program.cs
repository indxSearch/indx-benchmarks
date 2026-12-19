using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Indx.Api;

// The Indx package from NuGet on this machine: indexing, searching, a filter, facets, an insert, and
// the 100 000 record limit without a licence. Exit code 0 when everything is right.
Console.WriteLine($"{RuntimeInformation.OSDescription}, {RuntimeInformation.OSArchitecture}, {RuntimeInformation.RuntimeIdentifier}, {RuntimeInformation.FrameworkDescription}");
var failures = new List<string>();
void Check(bool ok, string what) { if (!ok) failures.Add(what); }

// 1. A small catalogue, made here so the smoke needs no files.
string[] colours = ["red", "green", "blue", "black", "white"];
string[] things = ["bicycle", "kettle", "lamp", "chair", "guitar", "teapot", "backpack", "camera"];
var sb = new StringBuilder("[");
int n = 0;
for (int i = 0; i < 2_000; i++)
{
    if (i > 0) sb.Append(',');
    string title = $"{colours[i % colours.Length]} {things[i % things.Length]} model {i}";
    sb.Append($"{{\"id\":{i},\"title\":\"{title}\",\"colour\":\"{colours[i % colours.Length]}\",\"price\":{10 + i % 500}}}");
    n++;
}
sb.Append(']');
var json = Encoding.UTF8.GetBytes(sb.ToString());

var clock = Stopwatch.StartNew();
using var engine = new SearchEngine();
engine.Init(new MemoryStream(json));
foreach (var f in engine.DocumentFields!.GetFieldList())
{
    if (f.Name == "title") { f.WordMatching = true; f.PatternMatching = PatternMatchingSetup.Default; }
    if (f.Name == "colour") { f.Filterable = true; f.Facetable = true; }
    if (f.Name == "price") { f.Filterable = true; f.Sortable = true; }
}
engine.Load(new MemoryStream(json));
engine.Index();
Console.WriteLine($"Init, Load, Index: {n} records in {clock.ElapsedMilliseconds} ms, state {engine.Status.SystemState}, version {engine.Status.Version}");
Check(engine.Status.SystemState == SystemState.Ready, $"not Ready after Index: {engine.Status.SystemState}");
Check(engine.Status.DocumentCount == n, $"document count {engine.Status.DocumentCount}, expected {n}");

// 2. Searches: exact, a typo, a prefix while typing, a filter, facets.
Result Search(string text, Filter? filter = null, bool facets = false) =>
    engine.Search(new Query(text, 10) { Filter = filter, EnableFacets = facets });
var exact = Search("blue kettle");
Console.WriteLine($"'blue kettle': {exact.Records.Length} rows, count {exact.Count}, first {engine.GetJsonDataOfKey(exact.Records.FirstOrDefault().DocumentKey)}");
Check(exact.Records.Length > 0, "'blue kettle' found nothing");
var typo = Search("gitar");
Check(typo.Records.Length > 0, "'gitar' (a typo) found nothing");
var typing = Search("backp");
Check(typing.Records.Length > 0, "'backp' (typing) found nothing");
var red = engine.CreateValueFilter("colour", "red", out string? filterError);
Check(red != null, $"value filter refused: {filterError}");
var filtered = Search("lamp", red);
Check(filtered.Records.Length > 0 && filtered.Records.All(r => engine.GetJsonDataOfKey(r.DocumentKey).Contains("\"red\"")), "the colour filter let another colour through, or found nothing");
var faceted = Search("model", facets: true);
Check(faceted.Facets != null && faceted.Facets.ContainsKey("colour"), "no colour facet");

// 3. A dynamic insert is searchable at once.
Check(engine.InsertJsonRecord("{\"id\":99999,\"title\":\"purple xylophone\",\"colour\":\"purple\",\"price\":42}", out string insertError), $"insert refused: {insertError}");
Check(Search("xylophone").Records.Length == 1, "an inserted record is not found");

// 4. A configuration saved to a file and read back.
var file = Path.Combine(Path.GetTempPath(), $"indx-smoke-{Guid.NewGuid():N}.json");
ConfigurationParameters.Default.Save(file);
Check(ConfigurationParameters.Load(file).Indexer.MaxSearchTextLength == ConfigurationParameters.Default.Indexer.MaxSearchTextLength, "a saved configuration reads back with other values");
File.Delete(file);

// 5. The licence: none here, and the limit that gives.
var licence = engine.Status.LicenseInfo;
Console.WriteLine($"licence: licensed {licence?.Licensed}, limit {licence?.DocumentLimit}, {licence?.Description}");
{
    // No licence: the unlicensed limit, 100 000 records. 100 001 loaded keep 100 000 and say so,
    // and one more inserted is refused with the reason.
    Check(licence is { Licensed: false, ValidLicense: false, DocumentLimit: 100_000 }, $"no licence should be unlicensed with a limit of 100 000: {licence?.Licensed} {licence?.DocumentLimit}");
    var big = new StringBuilder("[");
    for (int i = 0; i < 100_001; i++) { if (i > 0) big.Append(','); big.Append("{\"id\":").Append(i).Append(",\"name\":\"item ").Append(i).Append("\"}"); }
    var bytes = Encoding.UTF8.GetBytes(big.Append(']').ToString());
    using var capped = new SearchEngine();
    capped.Init(new MemoryStream(bytes));
    foreach (var f in capped.DocumentFields!.GetFieldList()) if (f.Name == "name") f.WordMatching = true;
    capped.Load(new MemoryStream(bytes));
    capped.Index();
    Console.WriteLine($"100 001 records with no licence: {capped.Status.DocumentCount} kept, exceeded {capped.Status.LicenseInfo?.DocumentLimitExceeded}");
    Check(capped.Status.DocumentCount == 100_000, $"100 001 records without a licence kept {capped.Status.DocumentCount}, not 100 000");
    Check(capped.Status.LicenseInfo?.DocumentLimitExceeded == true, "100 001 records without a licence did not meet the limit");
    bool inserted = capped.InsertJsonRecord("{\"id\":200000,\"name\":\"one more\"}", out string refusal);
    Console.WriteLine($"one more inserted: {(inserted ? "accepted" : "refused")}: {refusal}");
    Check(!inserted, "an insert past the limit was accepted");
    Check(refusal.Contains("document limit of 100000 records"), $"the refusal does not give the reason: {refusal}");
    Check(capped.Status.DocumentCount == 100_000, $"after the refused insert {capped.Status.DocumentCount} records");
}

if (failures.Count > 0)
{
    Console.Error.WriteLine("SMOKE TEST FAILED:");
    foreach (var f in failures) Console.Error.WriteLine("  - " + f);
    return 1;
}
Console.WriteLine("smoke test OK");
return 0;
