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
