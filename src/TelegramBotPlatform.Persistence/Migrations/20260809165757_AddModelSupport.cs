using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TelegramBotPlatform.Persistence.Migrations;

/// <inheritdoc />
public partial class AddModelSupport : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BotModelConfigurations",
            schema: "platform",
            columns: table => new
            {
                BotId = table.Column<long>(type: "bigint", nullable: false),
                Model = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                SystemPrompt = table.Column<string>(type: "text", nullable: true),
                Temperature = table.Column<float>(type: "real", nullable: true),
                TopP = table.Column<float>(type: "real", nullable: true),
                RequestsPerMinute = table.Column<int>(type: "integer", nullable: true),
                ContextCharacterLimit = table.Column<int>(type: "integer", nullable: true),
                AnswerCharacterLimit = table.Column<int>(type: "integer", nullable: true),
                AttemptTimeout = table.Column<TimeSpan>(type: "interval", nullable: true),
                TotalBudget = table.Column<TimeSpan>(type: "interval", nullable: true),
                MaxRetries = table.Column<int>(type: "integer", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BotModelConfigurations", x => x.BotId);
                table.ForeignKey(
                    name: "FK_BotModelConfigurations_Bots_BotId",
                    column: x => x.BotId,
                    principalSchema: "platform",
                    principalTable: "Bots",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "BotModelUsage",
            schema: "platform",
            columns: table => new
            {
                BotId = table.Column<long>(type: "bigint", nullable: false),
                PeriodStart = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                RequestCount = table.Column<long>(type: "bigint", nullable: false),
                InputTokens = table.Column<long>(type: "bigint", nullable: false),
                OutputTokens = table.Column<long>(type: "bigint", nullable: false),
                BotLabel = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                BotRemoved = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BotModelUsage", x => x.BotId);
            });

        migrationBuilder.CreateTable(
            name: "ModelCredentials",
            schema: "platform",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                Scope = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                BotId = table.Column<long>(type: "bigint", nullable: true),
                EncryptedValue = table.Column<byte[]>(type: "bytea", nullable: false),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ModelCredentials", x => x.Id);
                table.ForeignKey(
                    name: "FK_ModelCredentials_Bots_BotId",
                    column: x => x.BotId,
                    principalSchema: "platform",
                    principalTable: "Bots",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_ModelCredentials_BotId",
            schema: "platform",
            table: "ModelCredentials",
            column: "BotId");

        migrationBuilder.CreateIndex(
            name: "IX_ModelCredentials_Scope_BotId",
            schema: "platform",
            table: "ModelCredentials",
            columns: new[] { "Scope", "BotId" },
            unique: true)
            .Annotation("Npgsql:NullsDistinct", false);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BotModelConfigurations",
            schema: "platform");

        migrationBuilder.DropTable(
            name: "BotModelUsage",
            schema: "platform");

        migrationBuilder.DropTable(
            name: "ModelCredentials",
            schema: "platform");
    }
}