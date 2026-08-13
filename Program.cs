using InventoryManagement.Data;
using InventoryManagement.Services;
using Quartz;

var builder =
    WebApplication.CreateBuilder(args);

builder.Services.AddControllersWithViews();

builder.Services.AddHttpClient();

// Backs the browser-session conversation history so follow-up
// questions to the AI Assistant can be understood in context.
builder.Services.AddDistributedMemoryCache();

builder.Services.AddSession(options =>
{
    options.IdleTimeout = TimeSpan.FromHours(4);
    options.Cookie.HttpOnly = true;
});

builder.Services.AddScoped<ProductRepository>();
builder.Services.AddScoped<SaleRepository>();

builder.Services.AddScoped<
    AiQueryHistoryRepository>();

builder.Services.AddScoped<
    DatabaseAgentService>();

builder.Services.AddScoped<
    DatabaseBrowserRepository>();

builder.Services.AddScoped<
    AutomationRepository>();

builder.Services.AddScoped<
    AutomationSchedulerService>();

// Runs scheduled automations in the background. The DI-backed job
// factory (default since Quartz.Extensions.Hosting registers it
// automatically) lets AutomationJob take DatabaseAgentService and
// AutomationRepository as constructor dependencies, same as any
// other scoped service in this app.
builder.Services.AddQuartz();

builder.Services.AddQuartzHostedService(options =>
{
    options.WaitForJobsToComplete = true;
});

var app = builder.Build();

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseSession();
app.UseAuthorization();

app.MapControllerRoute(
    name: "default",
    pattern:
        "{controller=Home}/{action=Index}/{id?}");

// Create the AI query history table on startup if it does not
// already exist, the same way the app's other non-EF tables
// (Sales, SaleItems, etc.) live outside of migrations.
using (var scope = app.Services.CreateScope())
{
    var historyRepository =
        scope.ServiceProvider
            .GetRequiredService<AiQueryHistoryRepository>();

    await historyRepository.EnsureTableExistsAsync();

    // Create the automation tables on first run, then re-register
    // every saved automation with the scheduler — Quartz's own
    // scheduler doesn't remember triggers across an app restart on
    // its own, so this has to happen explicitly every startup.
    var automationRepository =
        scope.ServiceProvider
            .GetRequiredService<AutomationRepository>();

    await automationRepository.EnsureTablesExistAsync();

    var automationScheduler =
        scope.ServiceProvider
            .GetRequiredService<AutomationSchedulerService>();

    var existingRules =
        await automationRepository.GetAllAsync();

    await automationScheduler.ScheduleAllExistingAsync(
        existingRules);
}

app.Run();
