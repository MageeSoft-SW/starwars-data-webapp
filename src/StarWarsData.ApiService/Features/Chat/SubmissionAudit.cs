using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver;
using StarWarsData.ApiService.Features.InternalAuth;
using StarWarsData.Models;

namespace StarWarsData.ApiService.Features.Chat;

/// <summary>Scoped to the trusted caller. No operation takes an owner from a route, query or request body.</summary>
public sealed class SubmissionAudit(IMongoClient mongo, IOptions<SettingsOptions> settings, IDataProtectionProvider keys, IInternalCaller caller, SubmissionRetention retention)
{
    readonly IMongoCollection<Entry> _rows = mongo.GetDatabase(settings.Value.DatabaseName).GetCollection<Entry>(Collections.ChatSubmissions);

    string Owner()
    {
        var identity =
            caller.UserId is { } user ? "account:" + user
            : caller.GuestProof is { } guest ? "guest:" + guest
            : throw new InvalidOperationException("No chat owner.");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
    }

    // Authenticate the owner and immutable metadata with the ciphertext. Copying a row's
    // payload to another owner or extending its lifetime must not yield a readable export.
    IDataProtector Protector(Entry row) => keys.CreateProtector("Chat.Submission.v1", row.Owner, row.Id, row.Surface, row.CreatedAt.ToString("O"), row.ExpiresAt.ToString("O"));

    public async Task RecordAsync(Guid submission, string surface, string text, CancellationToken ct)
    {
        await retention.EnsureAsync(ct);
        // MongoDB stores UTC milliseconds. Use that precision for the protection purpose too.
        var now = DateTime.UtcNow;
        now = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMillisecond));
        var owner = Owner();
        var row = new Entry
        {
            Id = $"{owner}:{submission:N}",
            Owner = owner,
            Surface = surface,
            CreatedAt = now,
            ExpiresAt = now.AddDays(settings.Value.SubmissionRetentionDays),
        };
        row.Ciphertext = Protector(row).Protect(text);
        try
        {
            await _rows.InsertOneAsync(row, cancellationToken: ct);
        }
        catch (MongoWriteException ex) when (ex.WriteError.Category == ServerErrorCategory.DuplicateKey)
        {
            // Retrying the same submission never overwrites it or refreshes its TTL.
        }
    }

    public async Task<IReadOnlyList<ExportItem>> ExportAsync(CancellationToken ct)
    {
        var owner = Owner();
        var now = DateTime.UtcNow;
        var rows = await _rows.Find(r => r.Owner == owner && r.ExpiresAt > now).SortBy(r => r.CreatedAt).ToListAsync(ct);
        return rows.Select(r => new ExportItem(r.Surface, r.CreatedAt, r.ExpiresAt, ExportText(r))).ToArray();
    }

    string ExportText(Entry row)
    {
        try
        {
            return Protector(row).Unprotect(row.Ciphertext);
        }
        catch (CryptographicException)
        {
            return "[Submission text unreadable]";
        }
    }

    public Task DeleteAsync(CancellationToken ct)
    {
        var owner = Owner();
        return _rows.DeleteManyAsync(r => r.Owner == owner, ct);
    }

    public sealed record ExportItem(string Surface, DateTime CreatedAt, DateTime ExpiresAt, string Text);

    sealed class Entry
    {
        [BsonId]
        public required string Id { get; init; }

        [BsonElement("owner")]
        public required string Owner { get; init; }

        [BsonElement("surface")]
        public required string Surface { get; init; }

        [BsonElement("createdAt")]
        public required DateTime CreatedAt { get; init; }

        [BsonElement("expiresAt")]
        public required DateTime ExpiresAt { get; init; }

        [BsonElement("ciphertext")]
        public string Ciphertext { get; set; } = "";
    }
}
