using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Vigiloom.Security.Domain.Intelligence;
using Vigiloom.Security.Persistence;

namespace Vigiloom.Security.Application.Intelligence.Advisories;

// GitHub can refresh the top-level EPSS score and contributor credits without changing updated_at.
// Keep the original bytes and digests for audit. Only compare decoded content on hash mismatch.
internal sealed record AdvisoryComparison(AdvisoryImportEntry Previous, AdvisoryImportEntry Incoming)
{
    internal static async Task<bool> MatchesAsync(SecurityAnalysisDbContext db, List<AdvisoryComparison> differences,
        CancellationToken token)
    {
        foreach (AdvisoryComparison[] batch in differences.Chunk(100))
        {
            ILookup<long, AdvisoryImportEntry> entries = batch.SelectMany(pair => new[] { pair.Previous, pair.Incoming })
                .ToLookup(entry => entry.PageRowId);
            long[] ids = entries.Select(group => group.Key).ToArray();
            Dictionary<AdvisoryImportEntry, JsonObject> records = new();
            IQueryable<AdvisoryImportPage> pages = db.AdvisoryImportPages.AsNoTracking().Where(page => ids.Contains(page.RowId));
            await foreach (AdvisoryImportPage page in pages.AsAsyncEnumerable().WithCancellation(token))
            {
                byte[] bytes = AdvisoryPageStorage.Decode(page.Payload);
                if (!SHA256.HashData(bytes).AsSpan().SequenceEqual(page.Digest)) return false;
                using JsonDocument document = JsonDocument.Parse(bytes);
                foreach (AdvisoryImportEntry entry in entries[page.RowId])
                {
                    if ((uint)entry.Ordinal >= (uint)document.RootElement.GetArrayLength()) return false;
                    JsonElement item = document.RootElement[entry.Ordinal];
                    byte[] raw = Encoding.UTF8.GetBytes(item.GetRawText());
                    if (item.GetProperty("ghsa_id").GetString() != entry.AdvisoryId ||
                        !SHA256.HashData(raw).AsSpan().SequenceEqual(entry.Digest)) return false;
                    JsonObject content = JsonNode.Parse(raw)!.AsObject();
                    content.Remove("epss");
                    content.Remove("credits");
                    records[entry] = content;
                }
            }
            foreach (AdvisoryComparison pair in batch)
                if (!records.TryGetValue(pair.Previous, out JsonObject? oldRecord) ||
                    !records.TryGetValue(pair.Incoming, out JsonObject? newRecord) ||
                    !JsonNode.DeepEquals(oldRecord, newRecord)) return false;
        }
        return true;
    }
}
