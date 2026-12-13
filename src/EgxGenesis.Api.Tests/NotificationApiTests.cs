using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;

namespace EgxGenesis.Api.Tests;

/// <summary>#82 / ADR-0037: the bell lists only the signed-in user's own notifications and
/// marking another user's row read answers the same 404 as an unknown id, so the endpoint
/// reveals nothing. Rows are seeded directly; delivery itself is OutboxTests.</summary>
[Collection("Postgres")]
public sealed class NotificationApiTests(AuditActionFixture db) : IClassFixture<AuditActionFixture>
{
    private static readonly Guid ApplicationId = Guid.Parse("82200000-0000-0000-0000-000000000001");

    [Fact]
    public async Task In_app_notification_listed()
    {
        await ClearAsync();
        var newer = await SeedAsync(AuditActionFixture.AdminUserId, "task.assigned",
            "لديك مهمة جديدة.", "You have a new task.", "/tasks/1", DateTimeOffset.UtcNow);
        var older = await SeedAsync(AuditActionFixture.AdminUserId, "draft.review",
            "توجد مسودة بانتظار مراجعتك.", "A Draft is waiting for your review.", "/review",
            DateTimeOffset.UtcNow.AddMinutes(-5));
        await SeedAsync(AuditActionFixture.ReviewerUserId, "task.assigned",
            "لديك مهمة جديدة.", "You have a new task.", "/tasks/2", DateTimeOffset.UtcNow);

        using var admin = await AuditActionFixture.CreateClientAsync(db.Factory, "admin");
        var response = await admin.GetAsync("/api/notifications?take=50&lang=en");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = (await response.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("items").EnumerateArray().ToArray();

        Assert.Equal([newer, older], items.Select(item => item.GetProperty("id").GetGuid()).ToArray());
        Assert.Equal("You have a new task.", items[0].GetProperty("message").GetString());
        Assert.Equal("/tasks/1", items[0].GetProperty("link").GetString());
        Assert.Equal(JsonValueKind.Null, items[0].GetProperty("readAt").ValueKind);

        var arabic = (await admin.GetFromJsonAsync<JsonElement>("/api/notifications?take=50&lang=ar"))
            .GetProperty("items")[0].GetProperty("message").GetString();
        Assert.Equal("لديك مهمة جديدة.", arabic);

        // take is clamped to 1..100: 0 becomes one row.
        var clamped = (await admin.GetFromJsonAsync<JsonElement>("/api/notifications?take=0&lang=en"))
            .GetProperty("items").EnumerateArray().ToArray();
        Assert.Single(clamped);

        using var reviewer = await AuditActionFixture.CreateClientAsync(db.Factory, "reviewer");
        var theirs = (await reviewer.GetFromJsonAsync<JsonElement>("/api/notifications?lang=en"))
            .GetProperty("items").EnumerateArray().ToArray();
        Assert.Single(theirs);
        Assert.Equal("/tasks/2", theirs[0].GetProperty("link").GetString());
    }

    [Fact]
    public async Task Another_users_notification_is_404()
    {
        await ClearAsync();
        var reviewers = await SeedAsync(AuditActionFixture.ReviewerUserId, "task.assigned",
            "لديك مهمة جديدة.", "You have a new task.", "/tasks/9", DateTimeOffset.UtcNow);
        var admins = await SeedAsync(AuditActionFixture.AdminUserId, "task.assigned",
            "لديك مهمة جديدة.", "You have a new task.", "/tasks/8", DateTimeOffset.UtcNow);

        using var admin = await AuditActionFixture.CreateClientAsync(db.Factory, "admin");

        // Another user's id and an unknown id are indistinguishable.
        foreach (var id in new[] { reviewers, Guid.NewGuid() })
        {
            var missing = await admin.PostAsync($"/api/notifications/{id}/read", content: null);
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Equal("notification_not_found",
                (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        }
        Assert.Null(await ReadAtAsync(reviewers));

        var own = await admin.PostAsync($"/api/notifications/{admins}/read", content: null);
        Assert.Equal(HttpStatusCode.NoContent, own.StatusCode);
        Assert.NotNull(await ReadAtAsync(admins));
    }

    private async Task ClearAsync()
    {
        await db.ScalarAsync<int>("DELETE FROM audit.notifications RETURNING 1");
        await db.ScalarAsync<int>("DELETE FROM audit.outbox_messages RETURNING 1");
    }

    private async Task<Guid> SeedAsync(Guid userId, string kind, string messageAr, string messageEn,
        string link, DateTimeOffset createdAt)
    {
        var id = Guid.NewGuid();
        var outboxId = Guid.NewGuid();
        await db.ScalarAsync<int>(
            "INSERT INTO audit.outbox_messages (id, application_id, kind, payload) VALUES ($1, $2, $3, '{}'::jsonb) RETURNING 1",
            outboxId, ApplicationId, kind);
        await db.ScalarAsync<int>(
            """
            INSERT INTO audit.notifications
                (id, application_id, user_id, outbox_message_id, kind, message_ar, message_en, link, created_at)
            VALUES ($1, $2, $3, $4, $5, $6, $7, $8, $9) RETURNING 1
            """,
            id, ApplicationId, userId, outboxId, kind, messageAr, messageEn, link, createdAt);
        return id;
    }

    private async Task<DateTime?> ReadAtAsync(Guid id)
    {
        await using var conn = new NpgsqlConnection(db.AdminConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT read_at FROM audit.notifications WHERE id = $1", conn);
        cmd.Parameters.AddWithValue(id);
        return await cmd.ExecuteScalarAsync() as DateTime?;
    }
}
