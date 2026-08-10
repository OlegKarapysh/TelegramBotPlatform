using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TelegramBotPlatform.Persistence.Migrations;

/// <inheritdoc />
public partial class AddBotStores : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BotStores",
            schema: "platform",
            columns: table => new
            {
                Id = table.Column<long>(type: "bigint", nullable: false)
                    .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                TelegramBotId = table.Column<long>(type: "bigint", nullable: false),
                BehaviorKey = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                BotId = table.Column<long>(type: "bigint", nullable: true),
                SchemaName = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                RoleName = table.Column<string>(type: "character varying(63)", maxLength: 63, nullable: false),
                Version = table.Column<int>(type: "integer", nullable: false),
                Bytes = table.Column<long>(type: "bigint", nullable: true),
                MeasuredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BotStores", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_BotStores_BotId",
            schema: "platform",
            table: "BotStores",
            column: "BotId",
            unique: true,
            filter: "\"BotId\" IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "IX_BotStores_TelegramBotId_BehaviorKey",
            schema: "platform",
            table: "BotStores",
            columns: new[] { "TelegramBotId", "BehaviorKey" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BotStores",
            schema: "platform");
    }
}