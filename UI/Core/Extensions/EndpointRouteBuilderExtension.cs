using JetFlow.UI.Handlers;
using JetFlow.UI.Helpers;
using JetFlow.UI.Interfaces;
using JetFlow.UI.Messages;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using System.Text;
using System.Text.Json;

namespace JetFlow.UI.Extensions;

/// <summary>
/// Extension methods for mapping JetFlow UI endpoints to an <see cref="IEndpointRouteBuilder"/>.
/// </summary>
public static class EndpointRouteBuilderExtension
{
    internal static IEndpointConventionBuilder MapQuery(
        this IEndpointRouteBuilder endpoints, string pattern, Delegate handler)
    {
        return endpoints.MapMethods(pattern, new[] { "QUERY" }, handler);
    }

    /// <summary>
    /// Registers the JetFlow UI endpoints (static web files, dashboard streams and namespace APIs) on the provided route builder.
    /// </summary>
    /// <param name="routeBuilder">The route builder to register endpoints on.</param>
    /// <returns>The same <see cref="IEndpointRouteBuilder"/> for chaining.</returns>
    public static IEndpointRouteBuilder RegisterJetflowUIEndpoints(this IEndpointRouteBuilder routeBuilder, JetflowUIConfig? config = null)
    {
        config??=new();
        var namespaceAccessCheck = config.CheckNamespacePermission??((context, permission, ns) => ValueTask.FromResult(true));
        return routeBuilder
            .RegisterConfigCall(config, namespaceAccessCheck)
            .RegisterWebFiles()
            .RegisterPerformanceEndpoints(namespaceAccessCheck)
            .RegisterNamespaceEndpoints(namespaceAccessCheck)
            .RegisterQueryEndpoints(namespaceAccessCheck)
            .RegisterScheduledEndpoints(namespaceAccessCheck)
            .RegisterWorkflowDefinitionEndpoints(namespaceAccessCheck)
            .RegisterActivityDefinitionEndpoints(namespaceAccessCheck);
    }

    private static IFileInfo LocateFile(IFileProvider fileProvider, string path)
    {
        var fileInfo = fileProvider.GetFileInfo($"/jetflow/{path}");
        if (fileInfo.Exists)
            return fileInfo;
        return fileProvider.GetFileInfo($"/_content/JetFlow.UI/jetflow/{path}");
    }

    private static IFileInfo LocateFile(IWebHostEnvironment webHostEnvironment, string path)
    {
        var fileInfo = LocateFile(webHostEnvironment.WebRootFileProvider, path);
        if (!fileInfo.Exists)
            fileInfo = LocateFile(webHostEnvironment.ContentRootFileProvider, path);
        return fileInfo;
    }

    private static IEndpointRouteBuilder RegisterConfigCall(this IEndpointRouteBuilder routeBuilder, JetflowUIConfig config, Func<HttpContext, Permissions,string?, ValueTask<bool>> permissionCheck)
    {
        routeBuilder.MapGet("/jetflow/config", async () =>
        {
            return Results.Ok(config);
        });
        routeBuilder.MapPost("/jetflow/hasPermission", async ([FromBody] Permissions permission, HttpContext context, [FromQuery] string? ns) =>
        {
            return Results.Ok(await permissionCheck(context, permission,ns));
        });
        return routeBuilder;
    }

    private static IEndpointRouteBuilder RegisterWebFiles(this IEndpointRouteBuilder routeBuilder)
    {
        routeBuilder.MapGet("/jetflow", async ([FromServices] IWebHostEnvironment webHostEnvironment) =>
        {
            var fileInfo = LocateFile(webHostEnvironment, "index.html");
            if (!fileInfo.Exists)
                return Results.NotFound();
            using var reader = new StreamReader(fileInfo.CreateReadStream(), Encoding.UTF8);
            var content = await reader.ReadToEndAsync();
            return Results.Content(content, "text/html; charset=utf-8");
        });
        routeBuilder.MapGet("/jetflow/resources/{fileName}", async (string fileName, [FromServices] IWebHostEnvironment webHostEnvironment) =>
        {
            var fileInfo = LocateFile(webHostEnvironment, $"resources/{fileName}");
            if (!fileInfo.Exists)
                return Results.NotFound();
            var provider = new FileExtensionContentTypeProvider();

            // 1. Detect content type from a file name or extension
            if (!provider.TryGetContentType(fileName, out var contentType))
                contentType = "application/octet-stream";
            else
                contentType+="; charset=utf-8";
            using var reader = new StreamReader(fileInfo.CreateReadStream(), Encoding.UTF8);
            var content = await reader.ReadToEndAsync();
            return Results.Content(content, contentType);
        });
        return routeBuilder;
    }

    private static IEndpointRouteBuilder RegisterPerformanceEndpoints(this IEndpointRouteBuilder routeBuilder, Func<HttpContext, Permissions, string?, ValueTask<bool>> namespaceAccessCheck)
    {
        routeBuilder
            .MapGet("/jetflow/dashboard", async (string? ns, HttpContext context, [FromServices] IActiveFlowService activeFlowService, [FromServices] IDbConnection dbConnection, CancellationToken cancellation) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                return TypedResults.ServerSentEvents(new DashboardEventStream(ns??string.Empty, activeFlowService, dbConnection));
            });
        routeBuilder
            .MapGet("/jetflow/performance/workflow", async ([FromQuery] string? ns, [FromQuery] string? workflowName, [FromQuery] DateTime startTime, [FromQuery] DateTime endTime, HttpContext context, [FromServices] IDbConnection dbConnection) => 
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                if (workflowName is null)
                    return Results.Ok(await dbConnection.ExtractWorkflowPerformanceDataAsync(ns, startTime.ToUniversalTime(), endTime.ToUniversalTime()));
                return Results.Ok(await dbConnection.ExtractWorkflowPerformanceDataAsync(ns, workflowName, startTime.ToUniversalTime(), endTime.ToUniversalTime()));
            });
        routeBuilder
            .MapGet("/jetflow/performance/workflow/latest", async ([FromQuery] string? ns, HttpContext context, [FromServices] IDbConnection dbConnection) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                return Results.Ok(await dbConnection.GetLatestWorkflowPerformanceDataAsync(ns));
            });
        routeBuilder
            .MapGet("/jetflow/performance/activity", async ([FromQuery] string? ns, [FromQuery] string? activityName, [FromQuery] DateTime startTime, [FromQuery] DateTime endTime, HttpContext context, [FromServices] IDbConnection dbConnection) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                if (activityName is null)
                    return Results.Ok(await dbConnection.ExtractActivityPerformanceDataAsync(ns, startTime.ToUniversalTime(), endTime.ToUniversalTime()));
                return Results.Ok(await dbConnection.ExtractActivityPerformanceDataAsync(ns, activityName, startTime.ToUniversalTime(), endTime.ToUniversalTime()));
            });
        routeBuilder
            .MapGet("/jetflow/performance/activity/latest", async ([FromQuery] string? ns, HttpContext context, [FromServices] IDbConnection dbConnection) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                return Results.Ok(await dbConnection.GetLatestActivityPerformanceDataAsync(ns));
            });
        return routeBuilder;
    }

    private static IEndpointRouteBuilder RegisterNamespaceEndpoints(this IEndpointRouteBuilder routeBuilder, Func<HttpContext, Permissions,string?, ValueTask<bool>> namespaceAccessCheck)
    {
        routeBuilder
            .MapGet("/jetflow/namespaces", async (HttpContext context,[FromServices] IConfigService configService, CancellationToken cancellation) =>
            {
                var namespaces = await configService.GetCurrentNamespacesAsync();
                IEnumerable<string?> result = [];
                foreach(var ns in namespaces)
                {
                    if (await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                        result = result.Append(ns);
                }
                return Results.Ok(result);
            });
        routeBuilder
            .MapPost("/jetflow/namespaces", async ([FromBody] string? ns, HttpContext context, [FromServices] IConfigService configService, CancellationToken cancellation) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.ModifyNamespaces, null))
                    return Results.Forbid();
                await configService.RegisterNamespaceAsync(ns);
                return Results.NoContent();
            });
        routeBuilder
            .MapDelete("/jetflow/namespaces/{ns}", async (string? ns, HttpContext context, [FromServices] IConfigService configService, CancellationToken cancellation) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.ModifyNamespaces, null))
                    return Results.Forbid();
                await configService.UnregisterNamespaceAsync(ns);
                return Results.NoContent();
            });
        return routeBuilder;
    }

    private static IEndpointRouteBuilder RegisterQueryEndpoints(this IEndpointRouteBuilder routeBuilder, Func<HttpContext, Permissions,string?, ValueTask<bool>> namespaceAccessCheck)
    {
        routeBuilder
            .MapQuery("/jetflow/query/activeflows", async ([FromBody] WorkflowQuery query, HttpContext context, [FromServices] IActiveFlowService activeFlowService,
            [FromServices] IConfigService configService, CancellationToken cancellation) =>
            {
                if (query is null)
                    return Results.BadRequest("Query parameter is required.");
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, query.WorkflowNamespace))
                    return Results.Forbid();
                var result = await activeFlowService.QueryActiveFlowsAsync(
                    query.WorkflowNamespace, 
                    query.WorkflowName, 
                    query.PageSize,
                    query.Offset,
                    (metaData) => CheckMetaData(metaData, query.MetaData),
                    (Func<JsonElement, bool>?)(query.Argument==null ? null : (arg) => CheckArgument(arg, query.Argument))
                );
                return Results.Ok(new WorkflowQueryResponse<ActiveWorkflow>(await WorkflowsHelper.MaskArgumentsAsync(configService, query.WorkflowNamespace, result), result.LastOffset));
            });
        routeBuilder
            .MapQuery("/jetflow/query/archivedflows", async ([FromBody] ArchivedWorkflowQuery query, HttpContext context, [FromServices] IDbConnection dbConnection,
            [FromServices] IConfigService configService, CancellationToken cancellation) =>
            {
                if (query is null)
                    return Results.BadRequest("Query parameter is required.");
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, query.WorkflowNamespace))
                    return Results.Forbid();
                var result = await dbConnection.FindArchivedWorkflowAsync(
                    query.WorkflowNamespace,
                    query.WorkflowName,
                    query.StartedAt,
                    query.CompletedAt,
                    query.Argument,
                    query.MetaData,
                    (int)query.Offset,
                    (int)query.PageSize
                );
                return Results.Ok(new WorkflowQueryResponse<ArchivedWorkflow>(await WorkflowsHelper.MaskArgumentsAsync(configService, query.WorkflowNamespace, result), (ulong)((int)query.Offset+result.Count())));
            });
        return routeBuilder;
    }

    private static IEndpointRouteBuilder RegisterScheduledEndpoints(this IEndpointRouteBuilder routeBuilder, Func<HttpContext, Permissions, string?, ValueTask<bool>> namespaceAccessCheck)
    {
        routeBuilder
            .MapGet("/jetflow/scheduledflows", async ([FromQuery]string ? ns, HttpContext context, [FromServices] IActiveFlowService activeFlowService, CancellationToken cancellation) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                var result = await activeFlowService.ListScheduledWorkflowsAsync(ns);
                return Results.Ok(result);
            });
        return routeBuilder;
    }

    private static IEndpointRouteBuilder RegisterWorkflowDefinitionEndpoints(this IEndpointRouteBuilder routeBuilder, Func<HttpContext, Permissions, string?, ValueTask<bool>> namespaceAccessCheck) {
        routeBuilder
            .MapGet("/jetflow/workflows", async ([FromQuery] string? ns, HttpContext context, [FromServices] IDbConnection dbConnection, CancellationToken cancellation) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                var result = await dbConnection.ListWorkflowsAsync(ns);
                return Results.Ok(result);
            });
        routeBuilder
            .MapGet("/jetflow/workflows/{workflowName}", async (string workflowName, [FromQuery] string? ns, HttpContext context, [FromServices] IDbConnection dbConnection, CancellationToken cancellation) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                var result = await dbConnection.GetWorkflowArgumentDefinitionAsync(ns, workflowName);
                if (result is null)
                    return Results.NotFound();
                return Results.Ok(result);
            });
        return routeBuilder;
    }

    private static IEndpointRouteBuilder RegisterActivityDefinitionEndpoints(this IEndpointRouteBuilder routeBuilder, Func<HttpContext, Permissions, string?, ValueTask<bool>> namespaceAccessCheck)
    {
        routeBuilder
            .MapGet("/jetflow/activities", async ([FromQuery] string? ns, HttpContext context, [FromServices] IDbConnection dbConnection, CancellationToken cancellation) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                var result = await dbConnection.ListActivitiesAsync(ns);
                return Results.Ok(result);
            });
        routeBuilder
            .MapGet("/jetflow/activities/{activityName}", async (string activityName, [FromQuery] string? ns, HttpContext context, [FromServices] IDbConnection dbConnection, CancellationToken cancellation) =>
            {
                if (!await namespaceAccessCheck(context, Permissions.AccessNamespace, ns))
                    return Results.Forbid();
                var result = await dbConnection.GetActivityArgumentDefinitionAsync(ns, activityName);
                if (result is null)
                    return Results.NotFound();
                return Results.Ok(result);
            });
        return routeBuilder;
    }

    private static bool CheckMetaData(Dictionary<string, string[]>? metaData, Dictionary<string, string?>? queryMetadata)
    {
        if (queryMetadata is null)
            return true;
        if (metaData is null)
            return false;
        foreach (var kvp in queryMetadata)
        {
            if (!metaData.TryGetValue(kvp.Key, out var values))
                return false;
            if (!values.Contains(kvp.Value))
                return false;
        }
        return true;
    }

    private static bool CheckArgument(JsonElement argument, IEnumerable<IArgumentFilter> argumentFilters)
    {
        foreach(var filter in argumentFilters)
        {
            if (!filter.IsMatch(argument))
                return false;
        }
        return true;
    }
}
