using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Reports.Api.Migrations;

/// <inheritdoc />
public partial class _20261212155334_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "BlockedUsers",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_BlockedUsers", x => x.UserId);
            });

        migrationBuilder.CreateTable(
            name: "KnownPosts",
            columns: table => new
            {
                PostId = table.Column<Guid>(type: "uuid", nullable: false),
                AuthorId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_KnownPosts", x => x.PostId);
            });

        migrationBuilder.CreateTable(
            name: "KnownUsers",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_KnownUsers", x => x.UserId);
            });

        migrationBuilder.CreateTable(
            name: "ReportedUserCounters",
            columns: table => new
            {
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                DistinctReporters = table.Column<int>(type: "integer", nullable: false),
                ThresholdAnnouncedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ReportedUserCounters", x => x.UserId);
            });

        migrationBuilder.CreateTable(
            name: "Reports",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ReporterId = table.Column<Guid>(type: "uuid", nullable: false),
                ReportedUserId = table.Column<Guid>(type: "uuid", nullable: false),
                PostId = table.Column<Guid>(type: "uuid", nullable: false),
                Reason = table.Column<string>(type: "text", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                Status = table.Column<string>(type: "text", nullable: false),
                LastSubmittedAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                RuleId = table.Column<string>(type: "text", nullable: true),
                Explanation = table.Column<string>(type: "text", nullable: true),
                Assessor = table.Column<string>(type: "text", nullable: true),
                RulesVersion = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Reports", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Reports_ReportedUserId",
            table: "Reports",
            column: "ReportedUserId");

        migrationBuilder.CreateIndex(
            name: "IX_Reports_ReporterId_ReportedUserId",
            table: "Reports",
            columns: new[] { "ReporterId", "ReportedUserId" },
            unique: true);

        migrationBuilder.CreateIndex(
            name: "IX_Reports_Status",
            table: "Reports",
            column: "Status");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "BlockedUsers");

        migrationBuilder.DropTable(
            name: "KnownPosts");

        migrationBuilder.DropTable(
            name: "KnownUsers");

        migrationBuilder.DropTable(
            name: "ReportedUserCounters");

        migrationBuilder.DropTable(
            name: "Reports");
    }
}
