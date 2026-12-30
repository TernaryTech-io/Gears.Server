using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Gears.Connectors.GoogleDrive.Testing;
using Gears.Licensing;
using static Gears.Server.Tests.GearsApp;

namespace Gears.Server.Tests;

/// <summary>
/// An API Data Source end to end: a Google spreadsheet, against the fake Google served over HTTP
/// (the connector's own, compiled in: the connector itself isn't referenced, so the server loads it
/// only as an installed package):
/// <list type="bullet">
/// <item>the connector's kind is listed as an API; the wizard's test counts the spreadsheet's
/// sheets, its schema lists them, and models are read for the sheet picked;</item>
/// <item>the data source is saved with its connector and credential, its settings in the Vault;</item>
/// <item>the server queries it live, and refuses a raw query;</item>
/// <item>the generated app reads the sheet and writes it back, and the server sees the write at once;</item>
/// <item>a workflow on the server runs the connector's nodes (Execute step tries one without writing);</item>
/// <item>a pipeline in the Worker reads it live, and the connector's node writes another sheet.</item>
/// </list>
/// Real builds and processes; needs a package feed with Gears.Core (eng/test-feed.sh,
/// or GEARS_PACKAGE_FEED). Minutes.
/// </summary>
[Trait("Category", "Integration")]
public class GoogleSheetsExitTests
{
    [Fact]
    public async Task A_spreadsheets_sheet_is_a_data_source_the_server_the_app_and_the_Worker_read_and_the_app_writes()
    {
        Assert.SkipUnless(Directory.Exists(PackageFeed) && Directory.EnumerateFiles(PackageFeed, "Gears.Core.*.nupkg").Any(),
            "No Gears.Core in the package feed: run eng/test-feed.sh (or set GEARS_PACKAGE_FEED).");
        var work = Path.Combine(Path.GetTempPath(), "ternary-gears-sheets", Guid.NewGuid().ToString("N"));
        var feed = Path.Combine(work, "feed");
        Directory.CreateDirectory(feed);
        await using var host = new HandlerHost<FakeGoogleDrive>(new FakeGoogleDrive());
        await host.StartAsync();
        var google = host.Handler;
        var spreadsheet = google.AddSpreadsheet(FakeGoogleDrive.MyDriveRoot, "Sales", "Leads");
        google.Sheet(spreadsheet).Row("Lead ID", "Name", "Value", "Due")
            .Row("L-1", "Acme", 1200, new FakeCell(46082d, "DATE", "m/d/yyyy")).Row("L-2", "Globex", 30, new FakeCell(46083d, "DATE", "m/d/yyyy"));
        google.AddSheet(spreadsheet, "Notes").Row("Note").Row("Call back");
        try
        {
            using var app = new GearsApp(Edition.Enterprise);
            var owner = await app.ActivateAsync();
            var id = (await Ok<JsonElement>(await owner.PostAsJsonAsync("/api/projects", new { name = "Sheet Link", provider = "Sqlite" }, Json))).GetProperty("id").GetString()!;
            var note = new { name = "Memo", properties = new[] { new { name = "Text", type = "String", maxLength = 100 } } };
            await SaveModelAsync(owner, id, new { models = new[] { note } });
            var environment = $"/api/projects/{id}/environments/development";

            // ---- The connector, installed and added to the project, and a service account ----
            CopyConnector("Gears.Connectors.GoogleDrive", feed);
            await Ok<JsonElement>(await owner.PutAsJsonAsync("/api/package-feeds", new { feeds = new[] { new { name = "local", source = feed }, new { name = "nuget.org", source = "https://api.nuget.org/v3/index.json" } } }, Json));
            await Ok<JsonElement>(await owner.PostAsJsonAsync("/api/installed-connectors", new { id = "Gears.Connectors.GoogleDrive" }, Json));
            await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/installed-connectors", new { id = "Gears.Connectors.GoogleDrive" }, Json));
            await Ok<JsonElement>(await owner.PutAsJsonAsync($"{environment}/vault/Google/credential", new
            {
                shape = "google-service-account", fields = new { key = google.ServiceAccount(tokenUri: $"{host.Address}/token"), apiUrl = host.Address + "/" }
            }, Json));

            // ---- The wizard: the kind, the spreadsheet picker, the test, the sheets, and models for one ----
            var known = await Ok<JsonElement>(await owner.GetAsync($"{environment}/connectors"));
            var kind = Assert.Single(known.GetProperty("connectors").EnumerateArray().SelectMany(c => c.GetProperty("databases").EnumerateArray()), d => d.GetProperty("kind").GetString() == "GoogleSheets");
            Assert.Equal(("Api", true), (kind.GetProperty("provider").GetString(), kind.GetProperty("api").GetBoolean()));
            var offered = await Ok<JsonElement>(await owner.PostAsJsonAsync($"{environment}/connectors/options/google-drive.spreadsheets", new { settings = new { credential = "Google" } }, Json));
            Assert.Equal(spreadsheet, Assert.Single(offered.GetProperty("items").EnumerateArray()).GetProperty("value").GetString());
            var typed = new { provider = "Api", connector = "GoogleSheets", settings = new { spreadsheet, headerRow = 1 }, credential = "Google" };
            var tested = await Ok<JsonElement>(await owner.PostAsJsonAsync($"{environment}/data-sources/test-connection", typed, Json));
            Assert.Equal("2 tables", tested.GetProperty("serverVersion").GetString() ?? tested.GetProperty("database").GetString());
            await Problem(await owner.PostAsJsonAsync($"{environment}/data-sources/test-connection", new { provider = "Api", connectionString = "x" }, Json), 400, "validation");
            var wrong = await owner.PostAsJsonAsync($"{environment}/data-sources/test-connection", typed with { settings = new { spreadsheet = "missing", headerRow = 1 } }, Json);
            Assert.Contains("Google Sheets has no such spreadsheet", await wrong.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            await Ok<JsonElement>(await owner.PutAsJsonAsync($"{environment}/data-sources/connection/Sales.Settings", new { connector = "GoogleSheets", typed.settings, description = "The sales spreadsheet" }, Json));
            var saved = new { provider = "Api", secret = "Sales.Settings", connector = "GoogleSheets", credential = "Google" };
            var listed = await Ok<JsonElement>(await owner.PostAsJsonAsync($"{environment}/data-sources/schema", saved, Json));
            Assert.Equal(["Leads", "Notes"], listed.EnumerateArray().Select(t => t.GetProperty("name").GetString()));
            var parsed = await Ok<JsonElement>(await owner.PostAsJsonAsync($"{environment}/data-sources/schema/models", new
            {
                saved.provider, saved.secret, saved.connector, saved.credential, tables = new[] { new { name = "Leads" } }, taken = new[] { "Memo" }
            }, Json));
            var model = JsonNode.Parse(Assert.Single(parsed.GetProperty("models").EnumerateArray()).GetRawText())!;
            Assert.Equal("Lead", (string?)model["name"]);
            model["source"] = "Sales";

            // ---- Saved: the file in git names the connector and credential, and not the spreadsheet ----
            var source = new { name = "Sales", kind = "Database", database = new { provider = "Api", readOnly = false, secret = "Sales.Settings", connector = "GoogleSheets", credential = "Google" } };
            var baseCommit = (await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/model"))).GetProperty("document").GetProperty("baseCommit").GetString();
            var started = await Ok<JsonElement>(await owner.PutAsJsonAsync($"/api/projects/{id}/model", new
            {
                document = new { baseCommit, models = new[] { JsonSerializer.SerializeToNode(note, Json)!, model }, dataSources = new[] { source } }, confirmed = true
            }, Json));
            if (started.TryGetProperty("run", out var run) && run.ValueKind == JsonValueKind.Object)
                await RunSucceedsAsync(owner, id, started);
            var options = await File.ReadAllTextAsync(Directory.EnumerateFiles(app.DataPath, "datasources.json", SearchOption.AllDirectories)
                .Single(f => !f.Contains(".deleted") && Path.GetFileName(Path.GetDirectoryName(f)) == ".gears"), TestContext.Current.CancellationToken);
            Assert.Contains("GoogleSheets", options);
            Assert.DoesNotContain(spreadsheet, options);
            var check = await Ok<JsonElement>(await owner.PostAsJsonAsync($"{environment}/data-sources/schema/check", new { saved.provider, saved.secret, saved.connector, saved.credential, models = new[] { model } }, Json));
            Assert.Equal(0, check.GetProperty("changes").GetArrayLength());

            // ---- Queried live on the server ----
            async Task<List<string?>> Names()
            {
                var ran = await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/query/run?environment=development&dataSource=Sales", new
                {
                    source = "Lead", columns = new[] { "Name", "Due" }, sort = new[] { new { field = "Value", descending = true } }, skip = 0, take = 25
                }, Json));
                return [.. ran.GetProperty("result").GetProperty("rows").EnumerateArray().Select(r => r[0].GetString())];
            }
            Assert.Equal(["Acme", "Globex"], await Names());
            var schema = await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/query/schema?environment=development&dataSource=Sales"));
            Assert.False(schema.GetProperty("canRaw").GetBoolean());

            // ---- The app reads the sheet, and writes it ----
            await RunSucceedsAsync(owner, id, await Ok<JsonElement>(await owner.PostAsync($"{environment}/app/start", null)));
            const string leads = "/apps/development/sheet-link/api/sales/lead";
            var entries = await Ok<JsonElement>(await owner.GetAsync($"{leads}?take=5"));
            Assert.Equal(2, entries.GetArrayLength());
            var property = entries[0].EnumerateObject().Select(p => p.Name).ToList();
            var created = await owner.PostAsJsonAsync(leads, new { leadId = "L-3", name = "Initech", value = 5000, due = "2026-03-05" }, Json);
            Assert.True(created.IsSuccessStatusCode, $"{(int)created.StatusCode} {await created.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)} ({string.Join(", ", property)})");
            var row = google.Sheet(spreadsheet).Values[3];
            Assert.Equal(["L-3", "Initech", 5000d, 46086d], row);
            // The server's own copy was read a moment ago, and is forgotten.
            Assert.Equal(["Initech", "Acme", "Globex"], await Names());
            var removed = await owner.DeleteAsync($"{leads}/L-1");
            Assert.True(removed.IsSuccessStatusCode, $"{(int)removed.StatusCode} {await removed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
            Assert.Equal(["Lead ID", "L-2", "L-3"], google.Sheet(spreadsheet).Values.Select(r => r[0]));

            // ---- A workflow, on the server: the connector's nodes read the sheet and change it ----
            var palette = await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/nodes"));
            var nodes = palette.GetProperty("nodeTypes").EnumerateArray().Where(t => t.GetProperty("onServer").GetBoolean()).Select(t => t.GetProperty("key").GetString()).ToList();
            Assert.Contains("google-sheets.get-rows", nodes);
            Assert.Contains("google-sheets.update-row", nodes);
            var workflow = new
            {
                name = "raise",
                nodes = new object[]
                {
                    new { id = "start", type = "ManualTrigger" },
                    new { id = "raise", type = "google-sheets.update-row", settings = (object)new { credential = "Google", spreadsheet, sheet = "Leads", match = "Lead ID",
                        values = new[] { new { name = "Lead ID", value = "L-2" }, new { name = "Value", value = "{{ worth }}" } } } }
                },
                connections = new[] { new { from = "start", output = "Success", to = "raise" } }
            };
            var kept = await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new { workflow }, Json));
            Assert.Equal(0, kept.GetProperty("issues").GetArrayLength());
            var stepped = await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/pipelines/step", new { pipeline = workflow, node = "raise", inputs = new[] { new { values = new { worth = 45 } } } }, Json));
            Assert.True(stepped.GetProperty("outcomes")[0].GetProperty("outcome").GetString() == "Success", stepped.GetRawText());
            Assert.Equal(30d, google.Sheet(spreadsheet).Values.Single(r => (string?)r[0] == "L-2")[2]);
            var went = await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows/run", new { workflow, values = new { worth = 45 } }, Json));
            Assert.True(went.GetProperty("status").GetString() == "Completed", went.GetRawText());
            Assert.Equal(45d, google.Sheet(spreadsheet).Values.Single(r => (string?)r[0] == "L-2")[2]);

            // ---- The Worker reads it as a data source, and the connector's node adds what it read to another sheet ----
            google.AddSheet(spreadsheet, "Copies").Row("Name", "Value");
            await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/pipelines", new
            {
                pipeline = new
                {
                    name = "leads",
                    nodes = new object[]
                    {
                        new { id = "read", type = "ExternalApi", settings = (object)new { source = "Sales", models = new[] { "Lead" } } },
                        new { id = "copy", type = "google-sheets.append-row", settings = (object)new { credential = "Google", spreadsheet, sheet = "Copies" } }
                    },
                    connections = new[] { new { from = "read", output = "Lead", to = "copy" } }
                }
            }, Json));
            await RunSucceedsAsync(owner, id, await Ok<JsonElement>(await owner.PostAsync($"{environment}/worker/start", null)));
            await WaitForAsync(async () =>
            {
                var worker = await Ok<JsonElement>(await owner.GetAsync($"{environment}/worker"));
                return worker.GetProperty("status").GetString() == "Running" && worker.GetProperty("commit").GetString() == worker.GetProperty("environmentCommit").GetString();
            });
            var runId = (await Ok<JsonElement>(await owner.PostAsJsonAsync($"{environment}/runs", new { pipeline = "leads" }, Json))).GetProperty("runId").GetString();
            var ended = default(JsonElement);
            await WaitForAsync(async () =>
            {
                ended = await Ok<JsonElement>(await owner.GetAsync($"{environment}/runs/{runId}"));
                return ended.GetProperty("status").GetString() is not ("Running" or "Queued" or "Pending");
            });
            Assert.True(ended.GetProperty("status").GetString() == "Completed", ended.GetRawText());
            var copies = google.Sheet(spreadsheet, "Copies").Values.Skip(1).OrderBy(r => r[0]).ToList();
            Assert.True(copies.Count == 2, ended.GetRawText());
            Assert.Equal([["Globex", 45d], ["Initech", 5000d]], copies);
        }
        finally
        {
            try { foreach (var file in Directory.EnumerateFiles(work, "*", SearchOption.AllDirectories)) File.SetAttributes(file, FileAttributes.Normal); Directory.Delete(work, recursive: true); }
            catch (Exception e) when (e is IOException or DirectoryNotFoundException or UnauthorizedAccessException) { /* a file still in use; the temp folder is cleaned up later */ }
        }
    }
}
