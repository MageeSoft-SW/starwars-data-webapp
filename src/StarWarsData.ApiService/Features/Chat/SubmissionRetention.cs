using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Driver;
using StarWarsData.Models;

namespace StarWarsData.ApiService.Features.Chat;

/// <summary>Migration 0027 is authoritative. Also enforce the TTL before the first insert on fresh local databases.</summary>
public sealed class SubmissionRetention(IMongoClient mongo, IOptions<SettingsOptions> settings)
{
    volatile bool _ready;

    public async Task EnsureAsync(CancellationToken ct)
    {
        if (_ready)
            return;

        var rows = mongo.GetDatabase(settings.Value.DatabaseName).GetCollection<BsonDocument>(Collections.ChatSubmissions);
        await rows.Indexes.CreateOneAsync(
            new CreateIndexModel<BsonDocument>(Builders<BsonDocument>.IndexKeys.Ascending("expiresAt"), new CreateIndexOptions { Name = "expiresAt_ttl", ExpireAfter = TimeSpan.Zero }),
            cancellationToken: ct
        );
        _ready = true;
    }
}
