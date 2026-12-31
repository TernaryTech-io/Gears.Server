using System.Text.Json.Nodes;
using Gears.Data;
using Gears.Automation;
using Gears.Pipelines;
using Gears.Projects;
using Gears.Records;
using Gears.Server.Auth;
using Gears.Workspaces;

namespace Gears.Server.Endpoints;

/// <summary>A workflow to save.</summary>
public sealed record WorkflowRequest(PipelineDefinition Workflow);

/// <summary>A run to start by hand: the workflow as drawn, and the values it starts with.</summary>
public sealed record WorkflowRunRequest(PipelineDefinition Workflow, JsonObject? Values);

/// <summary>A Web hook trigger to listen on for a test call: the workflow as drawn, and the trigger's node.</summary>
public sealed record WorkflowListenRequest(PipelineDefinition Workflow, string Node);

internal static class WorkflowEndpoints
{
    /// <summary>
    /// <c>/api/projects/{id}/workflows</c>: the workflows in <c>.gears/workflows</c>, as pipelines
    /// are (read by anyone on the project, saved by Builders on Development, each a commit), and
    /// their runs on the Gears server: started by hand (Builders, on Development, as drawn) and read
    /// with their traces.
    /// </summary>
    public static RouteGroupBuilder MapWorkflowEndpoints(this RouteGroupBuilder api)
    {
        var workflows = api.MapGroup("/projects/{id}/workflows").RequireAuthorization();

        workflows.MapGet("", async (string id, string? environment, ProjectService projects, WorkflowService service, HttpContext context, CancellationToken token) =>
            Results.Ok(await service.ListAsync(Access(projects, context, id, ProjectRole.Viewer).Project, Kind(environment), token)));

        // The runs: of one workflow (?workflow=), or all; one with its trace.
        workflows.MapGet("/runs", (string id, string? workflow, ProjectService projects, WorkflowRunner runner, HttpContext context) =>
            Results.Ok(runner.List(Access(projects, context, id, ProjectRole.Viewer).Project, workflow)));
        workflows.MapGet("/runs/{runId}", (string id, string runId, ProjectService projects, WorkflowRunner runner, HttpContext context) =>
            Results.Ok(runner.Get(Access(projects, context, id, ProjectRole.Viewer).Project, runId)));

        // A run by hand, of the workflow as it's drawn, on Development.
        workflows.MapPost("/run", async (string id, WorkflowRunRequest request, ProjectService projects, WorkflowRunner runner, HttpContext context, CancellationToken token) =>
        {
            var project = Access(projects, context, id, ProjectRole.Builder).Project;
            var workflow = request.Workflow ?? throw new GearsException(GearsError.Validation, "Send the workflow to run.");
            return Results.Ok(await runner.RunAsync(project, context.CurrentUser(), workflow, request.Values, "Manual", token));
        });

        // Listen for a test call: the next one to the address it gives runs the workflow as it's drawn,
        // on Development. The Studio asks how it goes, and stops it.
        workflows.MapPost("/listen", (string id, WorkflowListenRequest request, ProjectService projects, WebHooks hooks, HttpContext context) =>
        {
            var project = Access(projects, context, id, ProjectRole.Builder).Project;
            var workflow = request.Workflow ?? throw new GearsException(GearsError.Validation, "Send the workflow to listen for.");
            return Results.Ok(hooks.Listen(project, context.CurrentUser(), workflow, request.Node ?? ""));
        });
        workflows.MapGet("/listen/{token}", (string id, string token, ProjectService projects, HookListeners listeners, HttpContext context) =>
            Results.Ok(listeners.Get(Access(projects, context, id, ProjectRole.Builder).Project, context.CurrentUser(), token)));
        workflows.MapDelete("/listen/{token}", (string id, string token, ProjectService projects, HookListeners listeners, HttpContext context) =>
        {
            listeners.Stop(Access(projects, context, id, ProjectRole.Builder).Project, context.CurrentUser(), token);
            return Results.NoContent();
        });

        workflows.MapGet("/{name}", async (string id, string name, string? environment, ProjectService projects, WorkflowService service, HttpContext context,
            CancellationToken token) =>
            Results.Ok(await service.GetAsync(Access(projects, context, id, ProjectRole.Viewer).Project, Kind(environment), name, token)));

        workflows.MapPost("/check", async (string id, WorkflowRequest request, ProjectService projects, WorkflowService service, EnvironmentService environments,
            HttpContext context, CancellationToken token) =>
        {
            var project = Access(projects, context, id, ProjectRole.Viewer).Project;
            return Results.Ok(await service.CheckAsync(project, EnvironmentSlug.Development, environments.Info(project, EnvironmentSlug.Development).AppliedCommit, Required(request), token));
        });

        workflows.MapPost("", async (string id, WorkflowRequest request, ProjectService projects, WorkflowService service, HttpContext context, CancellationToken token) =>
        {
            var project = Access(projects, context, id, ProjectRole.Builder).Project;
            var saved = await service.SaveAsync(project, context.CurrentUser(), Required(request), null, token);
            return Results.Created($"/api/projects/{id}/workflows/{saved.Pipeline.Name}", saved);
        });

        workflows.MapPut("/{name}", async (string id, string name, WorkflowRequest request, ProjectService projects, WorkflowService service, HttpContext context,
            CancellationToken token) =>
        {
            var project = Access(projects, context, id, ProjectRole.Builder).Project;
            return Results.Ok(await service.SaveAsync(project, context.CurrentUser(), Required(request), name, token));
        });

        workflows.MapDelete("/{name}", async (string id, string name, ProjectService projects, WorkflowService service, HttpContext context, CancellationToken token) =>
        {
            var project = Access(projects, context, id, ProjectRole.Builder).Project;
            return Results.Ok(new { commit = await service.DeleteAsync(project, context.CurrentUser(), name, token) });
        });

        return api;
    }

    /// <summary>
    /// <c>/hooks/{environment}/{app}/{path}</c>: another system's call to a workflow's Web hook
    /// trigger, checked by the trigger (a secret, a signature or an Api Key), not by Gears' sign-in.
    /// <c>/hooks-test/{token}/{path}</c>: a test call to one a Builder is listening on, answered the same way.
    /// </summary>
    public static IEndpointRouteBuilder MapWebHookEndpoints(this IEndpointRouteBuilder app)
    {
        app.Map("/hooks/{environment}/{stub}/{**path}", async (string environment, string stub, string? path, HttpContext context,
            ProjectService projects, WebHooks hooks, CancellationToken token) =>
        {
            var project = projects.FindByStub(stub) ?? throw new GearsException(GearsError.NotFound, $"No app is named {stub}.");
            return await AnswerAsync(context, call => hooks.CallAsync(project, HostingEndpoints.Kind(environment), path ?? string.Empty, call, token));
        }).AllowAnonymous();
        app.Map("/hooks-test/{listening}/{**path}", (string listening, string? path, HttpContext context, WebHooks hooks, CancellationToken token) =>
            AnswerAsync(context, call => hooks.TestAsync(listening, path ?? string.Empty, call, token))).AllowAnonymous();
        return app;
    }

    /// <summary>Reads the call, has <paramref name="answering"/> answer it, and writes the answer.</summary>
    private static async Task<IResult> AnswerAsync(HttpContext context, Func<HookCall, Task<HookAnswer>> answering)
    {
        var request = context.Request;
        // Kept until the answer starts: an error's answer is written afresh, without the headers set before it.
        Dictionary<string, string> browser = [];
        context.Response.OnStarting(() =>
        {
            foreach (var (name, value) in browser)
                context.Response.Headers[name] = value;
            return Task.CompletedTask;
        });
        var call = new HookCall(request.Method,
            request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase),
            request.Query.ToDictionary(q => q.Key, q => q.Value.ToString()), request.Body, request.ContentType)
        {
            Address = context.Connection.RemoteIpAddress, Origin = $"{request.Scheme}://{request.Host}", AllowBrowser = (name, value) => browser[name] = value
        };
        var answer = await answering(call);
        var headers = context.Response.Headers;
        // The content type is the answer's own, which has read the one among these.
        foreach (var (name, value) in answer.Headers.Where(h => !string.Equals(h.Key, "Content-Type", StringComparison.OrdinalIgnoreCase)))
            headers[name] = value;
        // It's sent from the Studio's own address, and may hold what a caller sent: a page in it runs no
        // scripts and isn't of this origin, so it can't act as whoever is signed in here. A PDF has no
        // access to its address, and browsers don't show one in a sandbox.
        if (answer.File is not { Shown: true, Type: "application/pdf" })
            headers.ContentSecurityPolicy = "sandbox allow-forms";
        headers.XContentTypeOptions = "nosniff";
        if (answer.Location is not null)
            headers.Location = answer.Location;
        if (answer.File is { } file)
        {
            if (answer.Status is 204 or 205 or 304)
            {
                await file.Content.DisposeAsync();
                return Results.StatusCode(answer.Status);
            }
            context.Response.StatusCode = answer.Status;
            if (file.Shown)
            {
                var shown = new Microsoft.Net.Http.Headers.ContentDispositionHeaderValue("inline");
                shown.SetHttpFileName(file.Name);
                headers.ContentDisposition = shown.ToString();
            }
            return Results.Stream(file.Content, file.Type, file.Shown ? null : file.Name);
        }
        return answer.Text is { } text ? Results.Text(text, answer.ContentType, System.Text.Encoding.UTF8, answer.Status) : Results.StatusCode(answer.Status);
    }

    private static PipelineDefinition Required(WorkflowRequest request)
        => request.Workflow ?? throw new GearsException(GearsError.Validation, "Send the workflow.");

    private static EnvironmentSlug Kind(string? environment) => HostingEndpoints.Kind(environment ?? "development");

    private static ProjectAccess Access(ProjectService projects, HttpContext context, string id, ProjectRole minimum)
        => projects.Get(context.CurrentUser(), Key.TryParse(id, out var key) ? key : throw new GearsException(GearsError.NotFound, "No such project."), minimum);
}
