using System.Net;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Raval.Core.Settings;
using Raval.Modules.Documents;
using Raval.Modules.Reports;
using Raval.Tests.Infrastructure;

namespace Raval.Tests.Core;

/// <summary>The «اسناد» and «گزارش‌ها» tabs of «عملیات و پشتیبان» (web/src/modules/admin/pages/Operations.tsx) edit these
/// sections through the settings endpoint: the names they read and send, and the permission they are shown for.</summary>
public class OperationsSettingsTests(TestApp app) : IClassFixture<TestApp>
{
    private static readonly string[] DocumentKeys =
    [
        "recycleBinDays", "maxZipEntries", "maxZipTotalMb", "chunkTargetTokens", "chunkMaxTokens", "chunkOverlapTokens", "maxExtractChars",
        "embedBatch", "ragContextChunks", "ragContextChars", "minRelevance", "minVectorSimilarity",
    ];

    private static readonly string[] ReportKeys =
    [
        "queryTimeoutSeconds", "maxRows", "cacheSeconds", "aiQuestions", "aiNarrative", "insightsEnabled", "aiRecommendations", "insightsAt",
    ];

    [DbFact]
    public async Task TheTabsEditTheDocumentsAndReportsSections()
    {
        await app.CreateUser("ops_admin", admin: true);
        await app.CreateUser("ops_user");
        var admin = await app.Login("ops_admin");
        var user = await app.Login("ops_user");

        // the page shows the tabs for manage_system, the permission of both sections
        var listed = (await admin.GetJson("/api/admin/settings")).AsArray().ToDictionary(s => s!["key"]!.GetValue<string>(), s => s!["permission"]!.GetValue<string>());
        Assert.Equal("manage_system", listed["documents"]);
        Assert.Equal("manage_system", listed["reports"]);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/admin/settings/documents")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync("/api/admin/settings/reports")).StatusCode);

        // every field the tabs show is a field of the section, and a save is what the modules then read
        var documents = (await admin.GetJson("/api/admin/settings/documents")).AsObject();
        var reports = (await admin.GetJson("/api/admin/settings/reports")).AsObject();
        Assert.Equal(DocumentKeys.Order(), documents.Select(p => p.Key).Order());
        Assert.Equal(ReportKeys.Order(), reports.Select(p => p.Key).Order());
        documents["recycleBinDays"] = 30;
        documents["minRelevance"] = 0.45;
        reports["insightsAt"] = "04:45";
        reports["aiQuestions"] = false;
        await admin.PutJson("/api/admin/settings/documents", documents);
        await admin.PutJson("/api/admin/settings/reports", reports);
        var settings = app.Services.GetRequiredService<SettingsService>();
        var d = await settings.Get<DocumentSettings>();
        var r = await settings.Get<ReportSettings>();
        Assert.Equal((30, 0.45), (d.RecycleBinDays, d.MinRelevance));
        Assert.Equal(("04:45", false), (r.InsightsAt, r.AiQuestions));
    }
}
