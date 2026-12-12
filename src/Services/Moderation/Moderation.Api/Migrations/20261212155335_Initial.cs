using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Moderation.Api.Migrations;

/// <inheritdoc />
public partial class _20261212155335_Initial : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "Assessments",
            columns: table => new
            {
                PostId = table.Column<Guid>(type: "uuid", nullable: false),
                ConfigurationId = table.Column<string>(type: "text", nullable: false),
                RulesVersion = table.Column<string>(type: "text", nullable: false),
                Verdict = table.Column<string>(type: "text", nullable: false),
                RuleId = table.Column<string>(type: "text", nullable: true),
                Explanation = table.Column<string>(type: "text", nullable: false),
                Assessor = table.Column<string>(type: "text", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Assessments", x => new { x.PostId, x.RulesVersion, x.ConfigurationId });
            });

        migrationBuilder.CreateTable(
            name: "Jobs",
            columns: table => new
            {
                PostId = table.Column<Guid>(type: "uuid", nullable: false),
                ConfigurationId = table.Column<string>(type: "text", nullable: false),
                AvailableAtUtc = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                LeaseToken = table.Column<Guid>(type: "uuid", nullable: true),
                Attempts = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Jobs", x => new { x.PostId, x.ConfigurationId });
            });

        migrationBuilder.CreateTable(
            name: "Posts",
            columns: table => new
            {
                PostId = table.Column<Guid>(type: "uuid", nullable: false),
                AuthorId = table.Column<Guid>(type: "uuid", nullable: false),
                Content = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Posts", x => x.PostId);
            });

        migrationBuilder.CreateTable(
            name: "Reports",
            columns: table => new
            {
                ReportId = table.Column<Guid>(type: "uuid", nullable: false),
                PostId = table.Column<Guid>(type: "uuid", nullable: false),
                ConfigurationId = table.Column<string>(type: "text", nullable: false),
                TraceParent = table.Column<string>(type: "text", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_Reports", x => x.ReportId);
            });

        migrationBuilder.CreateIndex(
            name: "IX_Jobs_ConfigurationId_AvailableAtUtc",
            table: "Jobs",
            columns: new[] { "ConfigurationId", "AvailableAtUtc" });

        migrationBuilder.CreateIndex(
            name: "IX_Reports_PostId_ConfigurationId",
            table: "Reports",
            columns: new[] { "PostId", "ConfigurationId" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "Assessments");

        migrationBuilder.DropTable(
            name: "Jobs");

        migrationBuilder.DropTable(
            name: "Posts");

        migrationBuilder.DropTable(
            name: "Reports");
    }
}
