using AgctorSDK.Core.ProjectMemory.Visual;
using AgctorSDK.Host.Models;
using AgctorSDK.Host.Services.Visual;
using FluentAssertions;
using Xunit;

namespace AgctorSDK.Host.IntegrationTests;

/// <summary>PRD-023f: inbox rows link to source photo for playground thumbnails.</summary>
public sealed class GenericInboxVisualEnricherTests
{
    [Fact]
    public async Task Enrich_keeps_explicit_source_asset_and_fills_legacy_rows_by_entity()
    {
        var catalog = new VisualAssetCatalogStore();
        var enricher = new GenericInboxVisualEnricher(catalog);
        // Use a temp catalog so the sample project does not need real photos.
        var root = Path.Combine(Path.GetTempPath(), "agctor-inbox-visual-" + Guid.NewGuid().ToString("N"));
        const string scenario = "person_3";
        const string assetId = "sample-asset-001";
        var assets = Path.Combine(root, "scenarios", scenario, "visual", "assets");
        Directory.CreateDirectory(assets);
        await File.WriteAllTextAsync(Path.Combine(assets, assetId + ".yaml"),
            """
            schemaVersion: 1.0
            assetId: sample-asset-001
            scenarioId: person_3
            projectId: sample-people-001
            state: inbox_pending
            subjects:
            - entityKey: maya
              role: primary
              displayName: Maya Chen
            """);

        try
        {
            var items = new List<GenericInboxPendingItemDto>
            {
                new()
                {
                    ProposalId = "p1",
                    EntityKey = "maya",
                    SourceAssetId = "explicit-asset"
                },
                new()
                {
                    ProposalId = "p2",
                    EntityKey = "maya"
                }
            };

            await enricher.EnrichWithSourceAssetsAsync(root, scenario, items, CancellationToken.None);

            items[0].SourceAssetId.Should().Be("explicit-asset");
            items[1].SourceAssetId.Should().Be(assetId);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }
}
