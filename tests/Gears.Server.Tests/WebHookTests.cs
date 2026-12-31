using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Gears.Data;
using Gears.Licensing;
using Gears.Projects;
using Gears.Records;
using static Gears.Server.Tests.GearsApp;

namespace Gears.Server.Tests;

/// <summary>
/// Automation A7, step 4a: another system calls a workflow's Web hook trigger at
/// /hooks/{environment}/{app}/{path}. The trigger checks the call (a secret in a header, or a
/// signature of the body, from the environment's Vault), and the caller is answered by a Respond
/// node, when the run is done, or at once. No Worker.
/// </summary>
public class WebHookTests
{
    [Fact]
    public async Task A_web_hook_starts_its_workflow_and_answers_the_caller()
    {
        using var app = new GearsApp(Edition.Enterprise);
        var owner = await app.ActivateAsync();
        var id = (await Ok<JsonElement>(await owner.PostAsJsonAsync("/api/projects", new { name = "Shop Hooks", provider = "Sqlite" }, Json))).GetProperty("id").GetString()!;
        await SaveModelAsync(owner, id, new { models = new[] { new { name = "Order", properties = new[] { new { name = "Number", type = "String", maxLength = 20 } } } } });
        await Ok<JsonElement>(await owner.PutAsJsonAsync($"/api/projects/{id}/environments/development/vault/HookSecret",
            new { description = "The shop's hook secret", value = "s3cret-for-tests" }, Json));
        var project = app.Services.GetRequiredService<IDataSourceProvider<IGearsRecord, Key>>().Find<GearsProject>(q => q.ToList()).Single(p => p.Id.ToString() == id);
        var stub = app.Services.GetRequiredService<ProjectService>().AppStub(project);
        var caller = app.CreateClient();

        // Orders: a secret header; a Respond node answers with what the rule decides.
        await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new
        {
            workflow = new
            {
                name = "orders",
                nodes = new object[]
                {
                    new { id = "hook", type = "WebHookTrigger", settings = (object)new { path = "orders", check = "secret", secret = "HookSecret", reply = "respondNode" } },
                    new { id = "big-enough", type = "Rule", settings = (object)new { condition = "{{ body.Amount > 0 }}", otherwise = "fail" } },
                    new { id = "accepted", type = "Respond", settings = (object)new { status = 201, body = "{{ body.Amount * 2 }}" } },
                    new { id = "refused", type = "Respond", settings = (object)new { status = 422, body = "{{ 'too small' }}" } }
                },
                connections = new[]
                {
                    new { from = "hook", output = "Success", to = "big-enough" }, new { from = "big-enough", output = "Success", to = "accepted" },
                    new { from = "big-enough", output = "Failure", to = "refused" }
                }
            }
        }, Json));
        HttpRequestMessage Call(string path, object body, string? secret, HttpMethod? method = null)
        {
            // As another system writes it: the names as they are.
            var request = new HttpRequestMessage(method ?? HttpMethod.Post, $"/hooks/development/{stub}/{path}")
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
            };
            if (secret is not null) request.Headers.Add("X-Gears-Secret", secret);
            return request;
        }

        var accepted = await caller.SendAsync(Call("orders", new { Amount = 5 }, "s3cret-for-tests"));
        Assert.Equal((HttpStatusCode.Created, "10"), (accepted.StatusCode, await accepted.Content.ReadAsStringAsync()));
        var refused = await caller.SendAsync(Call("orders", new { Amount = -1 }, "s3cret-for-tests"));
        Assert.Equal((HttpStatusCode.UnprocessableEntity, "\"too small\""), (refused.StatusCode, await refused.Content.ReadAsStringAsync()));

        // A call that fails its check, the wrong method, an unknown path.
        await Problem(await caller.SendAsync(Call("orders", new { Amount = 5 }, "wrong")), 401, "unauthorized");
        await Problem(await caller.SendAsync(Call("orders", new { Amount = 5 }, null)), 401, "unauthorized");
        await Problem(await caller.SendAsync(Call("orders", new { Amount = 5 }, "s3cret-for-tests", HttpMethod.Put)), 404, "not_found");
        await Problem(await caller.SendAsync(Call("nowhere", new { }, null)), 404, "not_found");

        // Signed: the HMAC of the body, answered with the last step's item when it's done.
        await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new
        {
            workflow = new
            {
                name = "signed",
                nodes = new object[] { new { id = "hook", type = "WebHookTrigger", settings = (object)new { path = "github/push", check = "signature", secret = "HookSecret", header = "X-Hub-Signature-256" } } },
                connections = Array.Empty<object>()
            }
        }, Json));
        var payload = """{"ref":"refs/heads/main"}""";
        HttpRequestMessage Signed(string signature)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/hooks/development/{stub}/github/push") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Hub-Signature-256", signature);
            return request;
        }
        var signature = "sha256=" + Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes("s3cret-for-tests"), Encoding.UTF8.GetBytes(payload)));
        var echoed = await Ok<JsonElement>(await caller.SendAsync(Signed(signature)));
        Assert.Equal(("refs/heads/main", "POST"), (echoed.GetProperty("body").GetProperty("ref").GetString(), echoed.GetProperty("method").GetString()));
        Assert.False(echoed.GetProperty("headers").TryGetProperty("authorization", out _));
        await Problem(await caller.SendAsync(Signed("sha256=" + new string('0', 64))), 401, "unauthorized");

        // A secret in a header (its own, or the one the trigger names) isn't in the run's values: neither answered, nor kept with the run.
        foreach (var (path, header) in new[] { ("quiet", (string?)null), ("quiet-named", "X-Shop-Key") })
        {
            await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new
            {
                workflow = new
                {
                    name = path,
                    nodes = new object[] { new { id = "hook", type = "WebHookTrigger", settings = (object)new { path, check = "secret", secret = "HookSecret", header } } },
                    connections = Array.Empty<object>()
                }
            }, Json));
            var request = Call(path, new { Amount = 5 }, null);
            request.Headers.Add(header ?? "X-Gears-Secret", "s3cret-for-tests");
            request.Headers.Add("X-Order", "A-1");
            var answer = await Ok<JsonElement>(await caller.SendAsync(request));
            Assert.Equal("A-1", answer.GetProperty("headers").GetProperty("x-order").GetString());
            Assert.DoesNotContain("s3cret-for-tests", answer.GetRawText());
            var kept = Assert.Single((await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/workflows/runs?workflow={path}"))).EnumerateArray());
            Assert.DoesNotContain("s3cret-for-tests", await owner.GetStringAsync($"/api/projects/{id}/workflows/runs/{kept.GetProperty("id").GetString()}"));
        }

        // JSON written in a Respond node is answered as JSON, with no expression needed.
        await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new
        {
            workflow = new
            {
                name = "fixed",
                nodes = new object[]
                {
                    new { id = "hook", type = "WebHookTrigger", settings = (object)new { path = "fixed", reply = "respondNode" } },
                    new { id = "reply", type = "Respond", settings = (object)new { body = "{ \"ok\": true }" } }
                },
                connections = new[] { new { from = "hook", output = "Success", to = "reply" } }
            }
        }, Json));
        Assert.True((await Ok<JsonElement>(await caller.SendAsync(Call("fixed", new { }, null)))).GetProperty("ok").GetBoolean());

        // At once: 202, and the run goes on; each call is kept as a run, by its trigger.
        await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new
        {
            workflow = new
            {
                name = "later",
                nodes = new object[] { new { id = "hook", type = "WebHookTrigger", settings = (object)new { path = "later", reply = "atOnce" } } },
                connections = Array.Empty<object>()
            }
        }, Json));
        var later = await caller.PostAsJsonAsync($"/hooks/development/{stub}/later", new { });
        Assert.Equal(HttpStatusCode.Accepted, later.StatusCode);
        await WaitForAsync(async () => (await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/workflows/runs?workflow=later"))).GetArrayLength() == 1);
        var runs = await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/workflows/runs?workflow=orders"));
        Assert.Equal(["Web hook orders", "Web hook orders"], runs.EnumerateArray().Select(r => r.GetProperty("trigger").GetString()));
        Assert.All(runs.EnumerateArray(), r => Assert.Equal("development", r.GetProperty("environment").GetString()));
    }

    [Fact]
    public async Task A_caller_gets_a_page_a_redirect_or_nothing_and_no_word_of_the_vault()
    {
        using var app = new GearsApp(Edition.Enterprise);
        var owner = await app.ActivateAsync();
        var id = (await Ok<JsonElement>(await owner.PostAsJsonAsync("/api/projects", new { name = "Shop Replies", provider = "Sqlite" }, Json))).GetProperty("id").GetString()!;
        await SaveModelAsync(owner, id, new { models = new[] { new { name = "Order", properties = new[] { new { name = "Number", type = "String", maxLength = 20 } } } } });
        await Ok<JsonElement>(await owner.PutAsJsonAsync($"/api/projects/{id}/environments/development/vault/StripeSecret",
            new { description = "Stripe's signing secret", value = "whsec_test" }, Json));
        var project = app.Services.GetRequiredService<IDataSourceProvider<IGearsRecord, Key>>().Find<GearsProject>(q => q.ToList()).Single(p => p.Id.ToString() == id);
        var stub = app.Services.GetRequiredService<ProjectService>().AppStub(project);
        var caller = app.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        Task<JsonElement> Save(string name, object hook, object? respond = null) => SaveAsync(owner, id, name, hook, respond);
        Task<HttpResponseMessage> Call(string path, string body = "{\"name\":\"<Ann>\"}", string? stripe = null)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/hooks/development/{stub}/{path}") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (stripe is not null) request.Headers.Add("Stripe-Signature", stripe);
            return caller.SendAsync(request);
        }

        // A page: sent as it's written, and kept from the Studio's own origin.
        await Save("page", new { path = "page", reply = "respondNode" }, new { respondsWith = "text", contentType = "text/html", body = "<h1>Hi {{ body.name }}</h1>" });
        var page = await Call("page");
        Assert.Equal((HttpStatusCode.OK, "text/html", "<h1>Hi <Ann></h1>"), (page.StatusCode, page.Content.Headers.ContentType!.MediaType, await page.Content.ReadAsStringAsync()));
        Assert.Equal(("sandbox allow-forms", "nosniff"), (page.Headers.GetValues("Content-Security-Policy").Single(), page.Headers.GetValues("X-Content-Type-Options").Single()));

        await Save("go", new { path = "go", reply = "respondNode" }, new { respondsWith = "redirect", address = "https://shop.example.com/?q={{ body.name }}", redirectCode = 303 });
        var go = await Call("go");
        Assert.Equal((HttpStatusCode.SeeOther, "https://shop.example.com/?q=%3CAnn%3E", ""), (go.StatusCode, go.Headers.Location!.AbsoluteUri, await go.Content.ReadAsStringAsync()));

        await Save("quiet", new { path = "quiet", reply = "respondNode" }, new { respondsWith = "noData" });
        Assert.Equal((HttpStatusCode.NoContent, ""), ((await Call("quiet")).StatusCode, await (await Call("quiet")).Content.ReadAsStringAsync()));
        // A status that can't have a body, with one written.
        await Save("unchanged", new { path = "unchanged", reply = "respondNode" }, new { status = 204, body = "Hi" });
        Assert.Equal(HttpStatusCode.NoContent, (await Call("unchanged")).StatusCode);

        // Stripe's signature, and one that's too old.
        await Save("stripe", new { path = "stripe", check = "signature", signature = "stripe", secret = "StripeSecret" });
        string Sign(DateTimeOffset at, string body) => $"t={at.ToUnixTimeSeconds()},v1=" + Convert.ToHexStringLower(
            HMACSHA256.HashData(Encoding.UTF8.GetBytes("whsec_test"), Encoding.UTF8.GetBytes($"{at.ToUnixTimeSeconds()}.{body}")));
        Assert.Equal(HttpStatusCode.OK, (await Call("stripe", "{}", Sign(DateTimeOffset.UtcNow, "{}"))).StatusCode);
        await Problem(await Call("stripe", "{}", Sign(DateTimeOffset.UtcNow.AddMinutes(-10), "{}")), 401, "unauthorized");
        await Problem(await Call("stripe", "{}"), 401, "unauthorized");

        // A secret the Vault doesn't have, or none named: refused, without saying so to the caller. The Studio says it.
        await Save("lost", new { path = "lost", check = "secret", secret = "NoSuchSecret" });
        var lost = await Call("lost");
        Assert.DoesNotContain("NoSuchSecret", await lost.Content.ReadAsStringAsync());
        await Problem(lost, 401, "unauthorized");
        var unnamed = await Save("unnamed", new { path = "unnamed", check = "signature" });
        await Problem(await Call("unnamed"), 401, "unauthorized");
        Assert.Contains(unnamed.GetProperty("issues").EnumerateArray(), i => i.GetProperty("path").GetString() == "nodes[hook].settings.secret");
    }

    [Fact]
    public async Task A_web_hooks_options_say_who_may_call_and_what_the_answer_holds()
    {
        using var app = new GearsApp(Edition.Enterprise);
        var owner = await app.ActivateAsync();
        var id = (await Ok<JsonElement>(await owner.PostAsJsonAsync("/api/projects", new { name = "Shop Options", provider = "Sqlite" }, Json))).GetProperty("id").GetString()!;
        await SaveModelAsync(owner, id, new { models = new[] { new { name = "Order", properties = new[] { new { name = "Number", type = "String", maxLength = 20 } } } } });
        var project = app.Services.GetRequiredService<IDataSourceProvider<IGearsRecord, Key>>().Find<GearsProject>(q => q.ToList()).Single(p => p.Id.ToString() == id);
        var stub = app.Services.GetRequiredService<ProjectService>().AppStub(project);
        var caller = app.CreateClient();
        Task<JsonElement> Save(string name, object hook, object? respond = null) => SaveAsync(owner, id, name, hook, respond);
        Task<HttpResponseMessage> Send(HttpMethod method, string path, HttpContent? content = null, params (string Name, string Value)[] headers)
        {
            var request = new HttpRequestMessage(method, $"/hooks/development/{stub}/{path}") { Content = content };
            foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
            return caller.SendAsync(request);
        }
        Task<HttpResponseMessage> Call(string path, params (string Name, string Value)[] headers)
            => Send(HttpMethod.Post, path, new StringContent("""{"name":"Ann","total":5}""", Encoding.UTF8, "application/json"), headers);
        static string? Told(HttpResponseMessage response, string header) => response.Headers.TryGetValues(header, out var values) ? string.Join(", ", values) : null;
        async Task<int> RunsAsync(string workflow) => (await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/workflows/runs?workflow={workflow}"))).GetArrayLength();

        // Another site's page: asked about first by its browser, told it may read the answer, and an error too.
        await Save("shop", new { path = "shop", method = "post", allowedOrigins = "https://shop.example.com", responseHeaders = new[] { new { name = "X-Name", value = "{{ body.name }}" } } });
        var asked = await Send(HttpMethod.Options, "shop", null, ("Origin", "https://shop.example.com"), ("Access-Control-Request-Method", "POST"), ("Access-Control-Request-Headers", "content-type"));
        Assert.Equal((HttpStatusCode.NoContent, "https://shop.example.com", "POST", "content-type"),
            (asked.StatusCode, Told(asked, "Access-Control-Allow-Origin"), Told(asked, "Access-Control-Allow-Methods"), Told(asked, "Access-Control-Allow-Headers")));
        Assert.Equal(0, await RunsAsync("shop"));
        var shop = await Call("shop", ("Origin", "https://shop.example.com"));
        Assert.Equal((HttpStatusCode.OK, "https://shop.example.com", "Origin", "Ann", "X-Name"),
            (shop.StatusCode, Told(shop, "Access-Control-Allow-Origin"), Told(shop, "Vary"), Told(shop, "X-Name"), Told(shop, "Access-Control-Expose-Headers")));
        var large = await Send(HttpMethod.Post, "shop", new ByteArrayContent(new byte[1024 * 1024 + 1]), ("Origin", "https://shop.example.com"));
        Assert.Equal("https://shop.example.com", Told(large, "Access-Control-Allow-Origin"));
        await Problem(large, 400, "validation");
        var other = await Call("shop", ("Origin", "https://evil.example.com"));
        Assert.Null(Told(other, "Access-Control-Allow-Origin"));
        await Problem(other, 403, "forbidden");
        var askedOther = await Send(HttpMethod.Options, "shop", null, ("Origin", "https://evil.example.com"), ("Access-Control-Request-Method", "POST"));
        Assert.Null(Told(askedOther, "Access-Control-Allow-Origin"));
        // The server's own pages, and a call that isn't a page's.
        Assert.Equal(HttpStatusCode.OK, (await Call("shop", ("Origin", "http://localhost"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await Call("shop")).StatusCode);
        Assert.Equal(3, await RunsAsync("shop"));

        // The test's caller has no address, so it's in no list; the caller isn't told why.
        var kept = await Save("inside", new { path = "inside", allowedIps = "10.0.0.0/8, office" });
        Assert.Contains(kept.GetProperty("issues").EnumerateArray(), i => i.GetProperty("path").GetString() == "nodes[hook].settings.allowedIps");
        var outside = await Call("inside");
        Assert.DoesNotContain("allow list", await outside.Content.ReadAsStringAsync());
        await Problem(outside, 403, "forbidden");
        await Save("people", new { path = "people", ignoreBots = true });
        await Problem(await Call("people", ("User-Agent", "Slackbot-LinkExpanding 1.0")), 403, "forbidden");
        Assert.Equal(HttpStatusCode.OK, (await Call("people", ("User-Agent", "GitHub-Hookshot/044aadd"))).StatusCode);
        Assert.Equal(1, await RunsAsync("people"));

        // What it answers with: a status, data, one value, text, or nothing.
        async Task<(HttpStatusCode, string?, string)> Answered(string path)
        {
            var answer = await Call(path);
            return (answer.StatusCode, answer.Content.Headers.ContentType?.MediaType, await answer.Content.ReadAsStringAsync());
        }
        await Save("data", new { path = "data", responseCode = "created", responseData = "{ \"hi\": {{ body.name }}, \"n\": {{ body.total * 2 }} }" });
        Assert.Equal((HttpStatusCode.Created, "application/json", """{"hi":"Ann","n":10}"""), await Answered("data"));
        await Save("value", new { path = "value", responseField = "body.total" });
        Assert.Equal((HttpStatusCode.OK, "application/json", "5"), await Answered("value"));
        await Save("text", new { path = "text", reply = "atOnce", responseCode = "ok", responseData = "Thanks, {{ body.name }}" });
        Assert.Equal((HttpStatusCode.OK, "text/plain", "Thanks, Ann"), await Answered("text"));
        await Save("typed", new { path = "typed", responseData = "<ok>{{ x }}</ok>", responseDataFixed = true, responseHeaders = new[] { new { name = "Content-Type", value = "application/xml" } } });
        Assert.Equal((HttpStatusCode.OK, "application/xml", "<ok>{{ x }}</ok>"), await Answered("typed"));
        await Save("nothing", new { path = "nothing", noBody = true });
        Assert.Equal((HttpStatusCode.NoContent, null, ""), await Answered("nothing"));
        await Save("nothing-yet", new { path = "nothing-yet", reply = "atOnce", noBody = true });
        Assert.Equal((HttpStatusCode.Accepted, null, ""), await Answered("nothing-yet"));

        // Raw body: the text as it came, not its JSON.
        await Save("raw", new { path = "raw", rawBody = true, responseField = "body" });
        Assert.Equal("""{"name":"Ann","total":5}""", JsonSerializer.Deserialize<string>((await Answered("raw")).Item3));
    }

    [Fact]
    public async Task A_web_hook_takes_files_and_answers_with_one()
    {
        using var app = new GearsApp(Edition.Enterprise);
        var owner = await app.ActivateAsync();
        var id = (await Ok<JsonElement>(await owner.PostAsJsonAsync("/api/projects", new { name = "Shop Files", provider = "Sqlite" }, Json))).GetProperty("id").GetString()!;
        await SaveModelAsync(owner, id, new { models = new[] { new { name = "Order", properties = new[] { new { name = "Number", type = "String", maxLength = 20 } } } } });
        var project = app.Services.GetRequiredService<IDataSourceProvider<IGearsRecord, Key>>().Find<GearsProject>(q => q.ToList()).Single(p => p.Id.ToString() == id);
        var stub = app.Services.GetRequiredService<ProjectService>().AppStub(project);
        var caller = app.CreateClient();
        byte[] scan = [37, 80, 68, 70, 0, 13, 10, 255, 10];
        async Task<string[]> FilesAsync() => [.. (await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/environments/development/files"))).EnumerateArray()
            .Select(f => f.GetProperty("fileName").GetString()!).Order(StringComparer.Ordinal)];

        // A form: its fields are the body, its file is kept, and sent straight back.
        await SaveAsync(owner, id, "scans", new { path = "scans", fileField = "scan", reply = "respondNode" },
            new { respondsWith = "file", file = "scan.id", fileName = "{{ body.number }}.pdf" });
        MultipartFormDataContent Form()
        {
            var file = new ByteArrayContent(scan);
            file.Headers.ContentType = new("application/pdf");
            return new MultipartFormDataContent { { new StringContent("A-1"), "number" }, { file, "upload", "lease.pdf" } };
        }
        var back = await caller.PostAsync($"/hooks/development/{stub}/scans", Form());
        Assert.Equal((HttpStatusCode.OK, "application/pdf", "attachment", "A-1.pdf"),
            (back.StatusCode, back.Content.Headers.ContentType!.MediaType, back.Content.Headers.ContentDisposition!.DispositionType, back.Content.Headers.ContentDisposition.FileName!.Trim('"')));
        Assert.Equal(scan, await back.Content.ReadAsByteArrayAsync());
        Assert.Equal("sandbox allow-forms", back.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Equal(["lease.pdf"], await FilesAsync());

        // The item: the file by its field's name too. A body that's the file itself has no fields.
        await SaveAsync(owner, id, "item", new { path = "item", fileField = "scan" }, null);
        var item = await Ok<JsonElement>(await caller.PostAsync($"/hooks/development/{stub}/item", Form()));
        Assert.Equal(("A-1", "lease.pdf"), (item.GetProperty("body").GetProperty("number").GetString(), item.GetProperty("body").GetProperty("upload").GetProperty("name").GetString()));
        Assert.Equal(item.GetProperty("scan").GetProperty("id").GetString(), item.GetProperty("body").GetProperty("upload").GetProperty("id").GetString());
        var bare = new ByteArrayContent(scan);
        bare.Headers.ContentType = new("image/png");
        var alone = await Ok<JsonElement>(await caller.PostAsync($"/hooks/development/{stub}/item", bare));
        Assert.EndsWith(".png", alone.GetProperty("scan").GetProperty("name").GetString());
        Assert.Equal(JsonValueKind.Null, alone.GetProperty("body").ValueKind);
        Assert.Equal(3, (await FilesAsync()).Length);

        // Shown in place: a PDF isn't sandboxed, as browsers show none that is.
        await SaveAsync(owner, id, "show", new { path = "show", method = "get", reply = "respondNode" }, new { respondsWith = "file", file = "query.file", fileShown = true });
        var shown = await caller.GetAsync($"/hooks/development/{stub}/show?file={item.GetProperty("scan").GetProperty("id").GetString()}");
        Assert.Equal((HttpStatusCode.OK, "inline", false), (shown.StatusCode, shown.Content.Headers.ContentDisposition!.DispositionType, shown.Headers.Contains("Content-Security-Policy")));

        // Without the option, a file isn't kept, and a body is held to 1 MB; a form cut short is refused.
        await SaveAsync(owner, id, "plain", new { path = "plain" }, null);
        await Ok<JsonElement>(await caller.PostAsync($"/hooks/development/{stub}/plain", Form()));
        var big = new ByteArrayContent(new byte[2 * 1024 * 1024]);
        big.Headers.ContentType = new("application/octet-stream");
        await Problem(await caller.PostAsync($"/hooks/development/{stub}/plain", big), 400, "validation");
        var cut = new ByteArrayContent("--XX\r\nContent-Disposition: form-data; name=\"a\"\r\n\r\nhel"u8.ToArray());
        cut.Headers.TryAddWithoutValidation("Content-Type", "multipart/form-data; boundary=XX");
        await Problem(await caller.PostAsync($"/hooks/development/{stub}/item", cut), 400, "validation");
        Assert.Equal(3, (await FilesAsync()).Length);
    }

    [Fact]
    public async Task A_caller_searches_the_files_then_gets_one_by_its_id()
    {
        using var app = new GearsApp(Edition.Enterprise);
        var owner = await app.ActivateAsync();
        var id = (await Ok<JsonElement>(await owner.PostAsJsonAsync("/api/projects", new { name = "Shop Finds", provider = "Sqlite" }, Json))).GetProperty("id").GetString()!;
        await SaveModelAsync(owner, id, new { models = new[] { new { name = "Customer", properties = new[] { new { name = "Name", type = "String", maxLength = 20 } } } } });
        var project = app.Services.GetRequiredService<IDataSourceProvider<IGearsRecord, Key>>().Find<GearsProject>(q => q.ToList()).Single(p => p.Id.ToString() == id);
        var stub = app.Services.GetRequiredService<ProjectService>().AppStub(project);
        var caller = app.CreateClient();
        foreach (var (name, tags) in new[] { ("invoice-7.pdf", "invoice,paid"), ("invoice-8.pdf", "invoice"), ("memo.txt", "") })
            await Ok<JsonElement>(await owner.PostAsync($"/api/projects/{id}/environments/development/files?fileName={name}&tags={tags}", new ByteArrayContent(Encoding.UTF8.GetBytes(name))));
        async Task<JsonElement> SaveFlowAsync(string name, object hook, params (string Id, string Type, object Settings)[] steps)
            => await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new
            {
                workflow = new
                {
                    name,
                    nodes = new object[] { new { id = "hook", type = "WebHookTrigger", settings = hook } }.Concat(steps.Select(s => (object)new { id = s.Id, type = s.Type, settings = s.Settings })).ToArray(),
                    connections = steps.Select((s, i) => new { from = i == 0 ? "hook" : steps[i - 1].Id, output = "Success", to = s.Id }).ToArray()
                }
            }, Json));

        // The list is the answer, just as it is. With no authentication, the trigger is warned about.
        var saved = await SaveFlowAsync("find", new { path = "find", method = "get" }, ("search", "FileSearch", new
        {
            search = new
            {
                criteria = new object[] { new { field = "FileName", @operator = "Contains", value = "{{ query.number }}" }, new { field = "Tags", @operator = "Equals", value = "invoice" } },
                sort = new { field = "FileName", descending = true }
            }
        }));
        var warning = Assert.Single(saved.GetProperty("issues").EnumerateArray());
        Assert.Equal(("nodes[hook].settings.check", "Warning"), (warning.GetProperty("path").GetString(), warning.GetProperty("severity").GetString()));
        async Task<JsonElement> Find(string query) => await Ok<JsonElement>(await caller.GetAsync($"/hooks/development/{stub}/find?{query}"));
        var one = await Find("number=7");
        Assert.Equal(["count", "results"], one.EnumerateObject().Select(p => p.Name));
        var file = Assert.Single(one.GetProperty("results").EnumerateArray());
        Assert.Equal((1, "invoice-7.pdf", 13, "App files", "application/pdf"), (one.GetProperty("count").GetInt32(), file.GetProperty("name").GetString(), file.GetProperty("size").GetInt32(),
            file.GetProperty("storage").GetString(), file.GetProperty("mimeType").GetString()));
        Assert.Equal(["id", "name", "size", "storage", "mimeType"], file.EnumerateObject().Select(p => p.Name));
        Assert.Equal(["invoice-8.pdf", "invoice-7.pdf"], (await Find("number=invoice")).GetProperty("results").EnumerateArray().Select(f => f.GetProperty("name").GetString()));
        Assert.Equal("""{"count":0,"results":[]}""", (await Find("number=nothing")).GetRawText());

        // A value left out finds nothing, rather than every invoice.
        const string noValue = "Name has no value to search by, so nothing was searched. Give it one, or remove it.";
        async Task<JsonElement> Fails(string path)
        {
            var answer = await caller.GetAsync($"/hooks/development/{stub}/{path}");
            Assert.Equal(HttpStatusCode.InternalServerError, answer.StatusCode);
            return await answer.Content.ReadFromJsonAsync<JsonElement>();
        }
        var blank = await Fails("find");
        Assert.Equal(["error", "runId"], blank.EnumerateObject().Select(p => p.Name));
        Assert.Equal(noValue, blank.GetProperty("error").GetString());
        var failed = (await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/workflows/runs/{blank.GetProperty("runId").GetString()}"))).GetProperty("trace")
            .EnumerateArray().Single(t => t.GetProperty("node").GetString() == "search").GetProperty("outcomes")[0];
        Assert.Equal(("Failure", noValue), (failed.GetProperty("outcome").GetString(), failed.GetProperty("message").GetString()));

        // Then one of them, by its id.
        await SaveFlowAsync("get", new { path = "get", method = "get", reply = "respondNode" }, ("file", "GetFile", new { by = "id", id = "{{ query.id }}" }), ("reply", "Respond", new { respondsWith = "file" }));
        Assert.Equal("invoice-7.pdf", await caller.GetStringAsync($"/hooks/development/{stub}/get?id={file.GetProperty("id").GetString()}"));

        // A Respond node the run never reached: 500 too. With something on the step's Failure, the workflow has it in hand.
        Assert.Contains("isn't a file's id", (await Fails("get?id=nope")).GetProperty("error").GetString());
        await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new
        {
            workflow = new
            {
                name = "handled",
                nodes = new object[]
                {
                    new { id = "hook", type = "WebHookTrigger", settings = new { path = "handled", method = "get" } }, new { id = "file", type = "GetFile", settings = new { by = "id", id = "{{ query.id }}" } },
                    new { id = "none", type = "SetValues", settings = new { values = new[] { new { name = "found", value = "false" } }, keepOthers = false } }
                },
                connections = new[] { new { from = "hook", output = "Success", to = "file" }, new { from = "file", output = "Failure", to = "none" } }
            }
        }, Json));
        Assert.Equal(HttpStatusCode.OK, (await caller.GetAsync($"/hooks/development/{stub}/handled?id=nope")).StatusCode);

        // Execute step runs it for real, as it only reads.
        var step = await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/pipelines/step", new
        {
            pipeline = new { name = "one", nodes = new[] { new { id = "search", type = "FileSearch", settings = new { search = new { text = "{{ word }}" } } } }, connections = Array.Empty<object>() },
            node = "search", inputs = new[] { new { values = new { word = "memo" } } }
        }, Json));
        Assert.Contains("memo.txt", step.GetRawText());
    }

    /// <summary>Saves a workflow with a Web hook trigger, and a Respond node after it when it has settings.</summary>
    private static async Task<JsonElement> SaveAsync(HttpClient owner, string id, string name, object hook, object? respond)
        => await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new
        {
            workflow = new
            {
                name,
                nodes = respond is null ? new object[] { new { id = "hook", type = "WebHookTrigger", settings = hook } }
                    : [new { id = "hook", type = "WebHookTrigger", settings = hook }, new { id = "reply", type = "Respond", settings = respond }],
                connections = respond is null ? Array.Empty<object>() : [new { from = "hook", output = "Success", to = "reply" }]
            }
        }, Json));
}

/// <summary>
/// Automation A7, step 4a, in another environment: a workflow promoted to Testing answers at
/// Testing's address, with Testing's Vault secret, and its models compiled as they were at
/// Testing's commit. Real builds and migrations (the promotion); needs the package feed.
/// </summary>
[Trait("Category", "Integration")]
public class WebHookEnvironmentTests
{
    [Fact]
    public async Task A_promoted_workflow_answers_in_its_environment()
    {
        Assert.SkipUnless(Directory.Exists(PackageFeed) && Directory.EnumerateFiles(PackageFeed, "Gears.Framework.*.nupkg").Any(),
            "No Gears.Data packages in the package feed: run eng/test-feed.sh (or set GEARS_PACKAGE_FEED).");
        using var app = new GearsApp(Edition.Enterprise);
        var owner = await app.ActivateAsync();
        var id = (await Ok<JsonElement>(await owner.PostAsJsonAsync("/api/projects", new { name = "Shop Stages", provider = "Sqlite" }, Json))).GetProperty("id").GetString()!;
        await AddEnvironmentsAsync(owner, id, "Testing");
        await SaveModelAsync(owner, id, new
        {
            models = new[] { new { name = "Order", properties = new[] { new { name = "Number", type = "String", maxLength = 5, required = true } } } }
        });
        await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new
        {
            workflow = new
            {
                name = "orders",
                nodes = new object[]
                {
                    new { id = "hook", type = "WebHookTrigger", settings = (object)new { path = "orders", check = "secret", secret = "HookSecret", reply = "respondNode" } },
                    new { id = "shape", type = "Map", settings = (object)new { target = "Order", mappings = new object[] { new { target = "Number", expression = "{{ body.Number }}" } } } },
                    new { id = "check", type = "Validate", settings = (object)new { otherwise = "fail" } },
                    new { id = "ok", type = "Respond", settings = (object)new { status = 201, body = "{{ Number }}" } },
                    new { id = "bad", type = "Respond", settings = (object)new { status = 422, body = "{{ 'invalid' }}" } }
                },
                connections = new[]
                {
                    new { from = "hook", output = "Success", to = "shape" }, new { from = "shape", output = "Success", to = "check" },
                    new { from = "check", output = "Success", to = "ok" }, new { from = "check", output = "Failure", to = "bad" }
                }
            }
        }, Json));
        var commit = (await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/environments")))[0].GetProperty("appliedCommit").GetString()!;
        await RunSucceedsAsync(owner, id, await Ok<JsonElement>(await owner.PostAsync($"/api/projects/{id}/environments/testing/promotion/preview", null)));
        await RunSucceedsAsync(owner, id, await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/environments/testing/promotion", new { commit, confirmed = true }, Json)));
        await Ok<JsonElement>(await owner.PutAsJsonAsync($"/api/projects/{id}/environments/development/vault/HookSecret", new { description = "Hooks", value = "dev-secret" }, Json));
        await Ok<JsonElement>(await owner.PutAsJsonAsync($"/api/projects/{id}/environments/testing/vault/HookSecret", new { description = "Hooks", value = "testing-secret" }, Json));
        var project = app.Services.GetRequiredService<IDataSourceProvider<IGearsRecord, Key>>().Find<GearsProject>(q => q.ToList()).Single(p => p.Id.ToString() == id);
        var stub = app.Services.GetRequiredService<ProjectService>().AppStub(project);
        var caller = app.CreateClient();
        Task<HttpResponseMessage> Call(string environment, string number, string secret)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, $"/hooks/{environment}/{stub}/orders")
            {
                Content = new StringContent($$"""{"Number":"{{number}}"}""", Encoding.UTF8, "application/json")
            };
            request.Headers.Add("X-Gears-Secret", secret);
            return caller.SendAsync(request);
        }

        // Testing's secret, and Order's rules as compiled at Testing's commit (Number: up to 5).
        var ok = await Call("testing", "A-1", "testing-secret");
        Assert.Equal((HttpStatusCode.Created, "\"A-1\""), (ok.StatusCode, await ok.Content.ReadAsStringAsync()));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await Call("testing", "TOO-LONG", "testing-secret")).StatusCode);
        await Problem(await Call("testing", "A-1", "dev-secret"), 401, "unauthorized");
        var runs = await Ok<JsonElement>(await owner.GetAsync($"/api/projects/{id}/workflows/runs?workflow=orders"));
        Assert.All(runs.EnumerateArray(), r => Assert.Equal("testing", r.GetProperty("environment").GetString()));
    }
}

/// <summary>
/// Workflow-Builder-Plan phase 6: a Builder listens for a test call, and the next one to the address
/// it gives runs the workflow as it's drawn, unsaved, with its real answer.
/// </summary>
public class WebHookListenTests
{
    [Fact]
    public async Task A_test_call_runs_the_workflow_as_its_drawn()
    {
        using var app = new GearsApp(Edition.Enterprise);
        var owner = await app.ActivateAsync();
        var id = (await Ok<JsonElement>(await owner.PostAsJsonAsync("/api/projects", new { name = "Trial Hooks", provider = "Sqlite" }, Json))).GetProperty("id").GetString()!;
        await SaveModelAsync(owner, id, new { models = new[] { new { name = "Order", properties = new[] { new { name = "Number", type = "String", maxLength = 20 } } } } });
        await Ok<JsonElement>(await owner.PutAsJsonAsync($"/api/projects/{id}/environments/development/vault/HookSecret",
            new { description = "The shop's hook secret", value = "s3cret-for-tests" }, Json));
        var project = app.Services.GetRequiredService<IDataSourceProvider<IGearsRecord, Key>>().Find<GearsProject>(q => q.ToList()).Single(p => p.Id.ToString() == id);
        var stub = app.Services.GetRequiredService<ProjectService>().AppStub(project);
        var caller = app.CreateClient();
        var listen = $"/api/projects/{id}/workflows/listen";

        object Orders(string answer, string reply = "respondNode") => new
        {
            name = "orders",
            nodes = new object[]
            {
                new { id = "hook", type = "WebHookTrigger", settings = (object)new { path = "orders", check = "secret", secret = "HookSecret", reply } },
                new { id = "answer", type = "Respond", settings = (object)new { status = 201, body = answer } }
            },
            connections = new[] { new { from = "hook", output = "Success", to = "answer" } }
        };
        async Task<string> Listen(object workflow) => (await Ok<JsonElement>(await owner.PostAsJsonAsync(listen, new { workflow, node = "hook" }, Json))).GetProperty("token").GetString()!;
        async Task<JsonElement> Now(string token) => await Ok<JsonElement>(await owner.GetAsync($"{listen}/{token}"));
        HttpRequestMessage Call(string address, string? secret = "s3cret-for-tests", HttpMethod? method = null)
        {
            var request = new HttpRequestMessage(method ?? HttpMethod.Post, address) { Content = new StringContent("""{"number": "N-1"}""", Encoding.UTF8, "application/json") };
            if (secret is not null)
                request.Headers.Add("X-Gears-Secret", secret);
            return request;
        }

        // The saved one answers with something else than the one drawn.
        await Ok<JsonElement>(await owner.PostAsJsonAsync($"/api/projects/{id}/workflows", new { workflow = Orders("{{ 'saved' }}") }, Json));
        var token = await Listen(Orders("{{ 'drawn ' + body.number }}"));
        var waiting = await Now(token);
        Assert.Equal(("Listening", "orders"), (waiting.GetProperty("state").GetString(), waiting.GetProperty("path").GetString()));

        // What the trigger refuses isn't the call listened for, and who listens is told why.
        await Problem(await caller.SendAsync(Call($"/hooks-test/{token}/orders", "wrong")), 401, "unauthorized");
        await Problem(await caller.SendAsync(Call($"/hooks-test/{token}/orders", method: HttpMethod.Put)), 404, "not_found");
        await Problem(await caller.SendAsync(Call($"/hooks-test/{token}/returns")), 404, "not_found");
        await Problem(await caller.SendAsync(Call("/hooks-test/0123456789abcdef/orders")), 404, "not_found");
        waiting = await Now(token);
        Assert.Equal("Listening", waiting.GetProperty("state").GetString());
        Assert.Equal(3, waiting.GetProperty("refused").GetArrayLength());
        Assert.Contains("returns", waiting.GetProperty("refused")[2].GetProperty("reason").GetString());

        // The real address goes on running what's saved.
        var real = await caller.SendAsync(Call($"/hooks/development/{stub}/orders"));
        Assert.Equal((HttpStatusCode.Created, "saved"), (real.StatusCode, await Said(real)));
        Assert.Equal("Listening", (await Now(token)).GetProperty("state").GetString());

        // One call: its answer, what it sent (without the secret), and its run.
        var answer = await caller.SendAsync(Call($"/hooks-test/{token}/orders?from=till"));
        Assert.Equal((HttpStatusCode.Created, "drawn N-1"), (answer.StatusCode, await Said(answer)));
        Assert.Contains("sandbox", answer.Headers.GetValues("Content-Security-Policy").Single());
        await Problem(await caller.SendAsync(Call($"/hooks-test/{token}/orders")), 404, "not_found");
        var done = await Now(token);
        Assert.Equal(("Done", 201), (done.GetProperty("state").GetString(), done.GetProperty("status").GetInt32()));
        var values = done.GetProperty("values");
        Assert.Equal(("N-1", "till", "POST"), (values.GetProperty("body").GetProperty("number").GetString(),
            values.GetProperty("query").GetProperty("from").GetString(), values.GetProperty("method").GetString()));
        Assert.DoesNotContain("s3cret-for-tests", done.GetRawText());
        var run = done.GetProperty("run");
        Assert.Equal(("Completed", "development", "Web hook orders (test)"), (run.GetProperty("status").GetString(), run.GetProperty("environment").GetString(), run.GetProperty("trigger").GetString()));
        Assert.Equal(["hook", "answer"], run.GetProperty("trace").EnumerateArray().Select(s => s.GetProperty("node").GetString()));

        // Answered at once: the run is told of when it's over.
        token = await Listen(Orders("{{ 'unread' }}", "atOnce"));
        Assert.Equal(HttpStatusCode.Accepted, (await caller.SendAsync(Call($"/hooks-test/{token}/orders"))).StatusCode);
        for (var i = 0; i < 50 && (await Now(token)).GetProperty("state").GetString() == "Running"; i++)
            await Task.Delay(100);
        done = await Now(token);
        Assert.Equal(("Done", 202, "Completed"), (done.GetProperty("state").GetString(), done.GetProperty("status").GetInt32(), done.GetProperty("run").GetProperty("status").GetString()));

        // Stopped, nothing listens there. A workflow that can't run isn't listened for.
        token = await Listen(Orders("{{ 1 }}"));
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"{listen}/{token}")).StatusCode);
        await Problem(await caller.SendAsync(Call($"/hooks-test/{token}/orders")), 404, "not_found");
        await Problem(await owner.GetAsync($"{listen}/{token}"), 404, "not_found");
        await Problem(await owner.PostAsJsonAsync(listen, new { workflow = Orders("{{ 1 }}"), node = "answer" }, Json), 400, "validation");
        await Problem(await owner.PostAsJsonAsync(listen, new
        {
            workflow = new { name = "orders", nodes = new object[] { new { id = "hook", type = "WebHookTrigger", settings = new { } } }, connections = Array.Empty<object>() }, node = "hook"
        }, Json), 400, "validation");
        Assert.Equal(HttpStatusCode.Unauthorized, (await caller.PostAsJsonAsync(listen, new { workflow = Orders("{{ 1 }}"), node = "hook" }, Json)).StatusCode);

        static async Task<string?> Said(HttpResponseMessage response)
        {
            var text = await response.Content.ReadAsStringAsync();
            return text.StartsWith('"') ? JsonSerializer.Deserialize<string>(text) : text;
        }
    }
}
