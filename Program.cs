using ComfyBlazorDemo.Components;
using ComfyBlazorDemo.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

// Configure HttpClient factory (required for ComfyApiService)
builder.Services.AddHttpClient();

// Register ComfyApiService as Scoped to maintain WebSocket connection for the session
// IMPORTANT: Must NOT use AddHttpClient<ComfyApiService>() as it registers as Transient
// which causes the service to be disposed immediately after use, closing the WebSocket
builder.Services.AddScoped<ComfyApiService>(serviceProvider =>
{
    var httpClientFactory = serviceProvider.GetRequiredService<IHttpClientFactory>();
    var httpClient = httpClientFactory.CreateClient();
    var configuration = serviceProvider.GetRequiredService<IConfiguration>();
    var logger = serviceProvider.GetRequiredService<ILogger<ComfyApiService>>();
    return new ComfyApiService(httpClient, configuration, logger);
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseAntiforgery();

app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

app.Run();
