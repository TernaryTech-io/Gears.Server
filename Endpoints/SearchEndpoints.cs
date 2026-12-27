using Gears.Data;
using Gears.Projects;
using Gears.Records;
using Gears.Search;
using Gears.Server.Auth;

namespace Gears.Server.Endpoints;

internal static class SearchEndpoints
{
    /// <summary>
    /// <c>POST /api/projects/{id}/environments/{kind}/search</c> (Search-Plan SR1): a search of an
    /// environment's records and files, for the Studio and the apps. Anyone who opens the
    /// environment's app may search (members, and people given the app, AU11), as far as model
    /// access (<c>Read | Search</c>) and the File Category grants let them.
    /// </summary>
    public static RouteGroupBuilder MapSearchEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/projects/{id}/environments/{kind}/search", async (string id, string kind, SearchRequest request, ProjectService projects,
            SearchService search, HttpContext context, CancellationToken token) =>
        {
            var environment = HostingEndpoints.Kind(kind);
            var access = projects.App(context, id, environment);
            return Results.Ok(await search.SearchAsync(access.Project, environment, new SearchCaller(access.Role, context.CurrentUser().Id), request, token));
        }).RequireAuthorization();

        // What the caller may search there, for the search form (SR2): the models and their fields.
        api.MapGet("/projects/{id}/environments/{kind}/search/schema", async (string id, string kind, ProjectService projects, SearchService search,
            HttpContext context, CancellationToken token) =>
        {
            var environment = HostingEndpoints.Kind(kind);
            var access = projects.App(context, id, environment);
            return Results.Ok(await search.SchemaAsync(access.Project, environment, new SearchCaller(access.Role, context.CurrentUser().Id), token));
        }).RequireAuthorization();

        // The environment's Search card (SR4): its search pipeline, engine, queue and indexes; Builders rebuild.
        api.MapGet("/projects/{id}/environments/{kind}/search/status", async (string id, string kind, ProjectService projects, SearchStatusService status,
            HttpContext context, CancellationToken token) =>
            Results.Ok(await status.StatusAsync(Access(projects, context, id, ProjectRole.Viewer).Project, HostingEndpoints.Kind(kind), token))).RequireAuthorization();
        api.MapPost("/projects/{id}/environments/{kind}/search/rebuild", async (string id, string kind, ProjectService projects, SearchStatusService status,
            HttpContext context, CancellationToken token) =>
            Results.Ok(new
            {
                runId = await status.RebuildAsync(Access(projects, context, id, ProjectRole.Builder).Project, HostingEndpoints.Kind(kind),
                    context.CurrentUser().Id.ToString(), token)
            })).RequireAuthorization();

        // The search settings (.gears/search.json, decision 4): anyone on the project reads them; Builders save them, committed to Development without a build.
        api.MapGet("/projects/{id}/search-settings", async (string id, ProjectService projects, SearchSettingsService settings, HttpContext context,
            CancellationToken token) => Results.Ok(await settings.GetAsync(Access(projects, context, id, ProjectRole.Viewer).Project, token))).RequireAuthorization();
        api.MapPut("/projects/{id}/search-settings", async (string id, SearchSettingsFile request, ProjectService projects, SearchSettingsService settings,
            HttpContext context, CancellationToken token) =>
            Results.Ok(await settings.SaveAsync(Access(projects, context, id, ProjectRole.Builder).Project, context.CurrentUser(), request, token))).RequireAuthorization();
        return api;
    }

    private static ProjectAccess Access(ProjectService projects, HttpContext context, string id, ProjectRole minimum)
        => projects.Get(context.CurrentUser(), Key.TryParse(id, out var key) ? key : throw new GearsException(GearsError.NotFound, "No such project."), minimum);
}

/// <summary>
/// Starts the environments' search pipelines when they have changes (Search-Plan SR3): every
/// <see cref="SearchTriggers.Every"/>, each environment when its Search changes trigger is due.
/// </summary>
internal sealed class SearchTriggerService(SearchTriggers triggers, Setup.SetupService setup, IHostApplicationLifetime lifetime,
    ILogger<SearchTriggerService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(Timeout.Infinite, lifetime.ApplicationStarted).ContinueWith(_ => { }, TaskScheduler.Default);
            while (!stoppingToken.IsCancellationRequested)
            {
                if (setup.IsComplete)
                {
                    try
                    {
                        await triggers.TickAsync(stoppingToken);
                    }
                    catch (Exception e) when (e is not OperationCanceledException)
                    {
                        logger.LogError(e, "The search pipelines couldn't be looked at.");
                    }
                }
                await Task.Delay(SearchTriggers.Every, stoppingToken);
            }
        }
        catch (OperationCanceledException) { }
    }
}
