using AcademicPages.Components;
using AcademicPages.Services;
using Microsoft.Extensions.FileProviders;
using Microsoft.FluentUI.AspNetCore.Components;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddFluentUIComponents();
builder.Services.AddSingleton<IContentService, FileSystemContentService>();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = new PhysicalFileProvider(Path.GetFullPath(app.Configuration["ContentSettings:AssetsDirectory"]!)),
    ServeUnknownFileTypes = true,
});

app.UseRouting();
app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.MapPost($"/reload_{app.Configuration["ContentSettings:ReloadToken"]}", (IContentService contentService, ILogger logger) =>
{
    try
    {
        contentService.Reload();
        var categories = contentService.GetCategories();
        return Results.Ok(new
        {
            status = "ok",
            message = "Content reloaded successfully",
            categories,
            count = categories.Count
        });
    }
    catch (Exception ex)
    {
        logger.LogError(ex, "Failed to reload content");
        return Results.Problem(statusCode: 500, title: "Failed to reload content", detail: ex.Message);
    }
});

app.Run();