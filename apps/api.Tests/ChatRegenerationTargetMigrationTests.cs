using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Taslim.Api.Domain;
using Taslim.Api.Persistence;
using Xunit;

namespace Taslim.Api.Tests;

public sealed class ChatRegenerationTargetMigrationTests
{
    [DisposablePostgresFact]
    public async Task Upgrading_keeps_ambiguous_regenerations_unbound_and_only_new_requests_store_targets()
    {
        const string previous = "20261130081500_EnforceMovieFinalMasterActiveRequest";
        const string candidate = "20261130092500_RecordChatRegenerationTarget";
        var connection = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ConnectionStrings__Postgres")!);
        var schema = $"chat_regeneration_{Guid.NewGuid():N}";
        await using var admin = new NpgsqlConnection(connection.ConnectionString);
        await admin.OpenAsync();
        await using var command = admin.CreateCommand();
        command.CommandText = $"CREATE SCHEMA \"{schema}\"";
        await command.ExecuteNonQueryAsync();
        connection.SearchPath = schema;
        connection.Pooling = false;
        try
        {
            var options = new DbContextOptionsBuilder<TaslimDbContext>().UseNpgsql(connection.ConnectionString,
                postgres => postgres.MigrationsHistoryTable("__EFMigrationsHistory", schema)).Options;
            await using var db = new TaslimDbContext(options);
            var migrator = db.Database.GetService<IMigrator>();
            await migrator.MigrateAsync(previous);
            var baseline = await db.Database.GetAppliedMigrationsAsync();
            Assert.Contains(previous, baseline);
            Assert.DoesNotContain(candidate, baseline);
            var now = DateTime.UtcNow;
            var conversation = new Conversation
            {
                Id = Guid.NewGuid(), Title = "Fixture", CreatedAt = now, UpdatedAt = now, NextMessageSequence = 4,
                Workspace = new Workspace { Id = Guid.NewGuid(), Name = "Fixture", Slug = schema, Type = WorkspaceType.Personal, CreatedAt = now, UpdatedAt = now },
                User = new ApplicationUser { Id = Guid.NewGuid(), DisplayName = "Fixture", CreatedAt = now, UpdatedAt = now },
            };
            db.Conversations.Add(conversation);
            await db.SaveChangesAsync();
            var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
            for (var index = 0; index < ids.Length; index++)
            {
                var role = index == 0 ? "User" : "Assistant";
                var requestId = index == 1 ? null : $"legacy-request-{index}";
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    INSERT INTO "ChatMessages" ("Id", "ConversationId", "Sequence", "Role", "Content", "Status", "CreatedAt", "RequestId")
                    VALUES ({ids[index]}, {conversation.Id}, {(long)index + 1}, {role}, {"fixture"}, {"Completed"}, {now}, {requestId})
                    """);
            }

            await migrator.MigrateAsync(candidate);
            var rows = await db.ChatMessages.AsNoTracking().OrderBy(message => message.Sequence).ToArrayAsync();
            Assert.Equal(ids, rows.Select(message => message.Id));
            Assert.All(rows, message => Assert.Null(message.RegenerationTargetMessageId));
            var next = new ChatMessage
            {
                Id = Guid.NewGuid(), ConversationId = conversation.Id, Sequence = 5, Role = ChatMessageRole.Assistant,
                Content = "new answer", Status = ChatMessageStatus.Completed, CreatedAt = now,
                RequestId = "new-request", RegenerationTargetMessageId = ids[1],
            };
            db.ChatMessages.Add(next);
            await db.SaveChangesAsync();
            Assert.Equal(ids[1], await db.ChatMessages.Where(message => message.Id == next.Id)
                .Select(message => message.RegenerationTargetMessageId).SingleAsync());

            // A schema downgrade keeps message history, but discards bindings created after upgrade.
            await migrator.MigrateAsync(previous);
            var downgraded = await db.Database.GetAppliedMigrationsAsync();
            Assert.Contains(previous, downgraded);
            Assert.DoesNotContain(candidate, downgraded);
            await migrator.MigrateAsync(candidate);
            var afterDowngrade = await db.ChatMessages.AsNoTracking().OrderBy(message => message.Sequence).ToArrayAsync();
            Assert.Equal(ids.Append(next.Id), afterDowngrade.Select(message => message.Id));
            Assert.All(afterDowngrade, message => Assert.Null(message.RegenerationTargetMessageId));
        }
        finally
        {
            command.CommandText = $"DROP SCHEMA \"{schema}\" CASCADE";
            await command.ExecuteNonQueryAsync();
        }
    }
}
