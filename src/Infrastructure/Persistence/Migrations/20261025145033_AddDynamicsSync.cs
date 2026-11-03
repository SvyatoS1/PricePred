using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace PricePred.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDynamicsSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_AuditLog_Source",
                table: "AuditLog");

            migrationBuilder.CreateTable(
                name: "DynamicsSyncRuns",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    FinishedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Succeeded = table.Column<bool>(type: "boolean", nullable: false),
                    Requested = table.Column<int>(type: "integer", nullable: false),
                    Received = table.Column<int>(type: "integer", nullable: false),
                    Updated = table.Column<int>(type: "integer", nullable: false),
                    Skipped = table.Column<int>(type: "integer", nullable: false),
                    Missing = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DynamicsSyncRuns", x => x.Id);
                    table.CheckConstraint("CK_DynamicsSyncRuns_Counts", "\"Requested\" >= 0 AND \"Received\" >= 0 AND \"Updated\" >= 0 AND \"Skipped\" >= 0 AND \"Missing\" >= 0");
                });

            migrationBuilder.CreateTable(
                name: "PricePushes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ProductId = table.Column<Guid>(type: "uuid", nullable: false),
                    ExternalProductId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Price = table.Column<decimal>(type: "numeric(18,4)", precision: 18, scale: 4, nullable: false),
                    RecommendationId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastError = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PricePushes", x => x.Id);
                    table.CheckConstraint("CK_PricePushes_Attempts", "\"Attempts\" >= 0");
                    table.CheckConstraint("CK_PricePushes_Price", "\"Price\" > 0");
                    table.CheckConstraint("CK_PricePushes_Status", "\"Status\" IN ('Pending', 'Succeeded', 'Failed', 'Superseded')");
                    table.ForeignKey(
                        name: "FK_PricePushes_PriceRecommendations_RecommendationId",
                        column: x => x.RecommendationId,
                        principalTable: "PriceRecommendations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PricePushes_Products_ProductId",
                        column: x => x.ProductId,
                        principalTable: "Products",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_AuditLog_Source",
                table: "AuditLog",
                sql: "\"Source\" IN ('Model', 'GuardrailSystem', 'Manager', 'Dynamics')");

            migrationBuilder.CreateIndex(
                name: "IX_DynamicsSyncRuns_FinishedAt",
                table: "DynamicsSyncRuns",
                column: "FinishedAt",
                descending: new bool[0]);

            migrationBuilder.CreateIndex(
                name: "IX_PricePushes_ProductId_CreatedAt",
                table: "PricePushes",
                columns: new[] { "ProductId", "CreatedAt" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "IX_PricePushes_RecommendationId",
                table: "PricePushes",
                column: "RecommendationId");

            migrationBuilder.CreateIndex(
                name: "IX_PricePushes_Status_NextAttemptAt",
                table: "PricePushes",
                columns: new[] { "Status", "NextAttemptAt" });

            migrationBuilder.CreateIndex(
                name: "UX_PricePushes_Unsettled",
                table: "PricePushes",
                column: "ProductId",
                unique: true,
                filter: "\"Status\" IN ('Pending', 'Failed')");

            // Both tables are history (what was sent to Dynamics, when prices were read): the runtime role may add and update
            // rows but never remove them. Default privileges granted it DELETE on new tables, so take that back here.
            migrationBuilder.Sql(@"
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'pricepred_app') THEN
                        REVOKE DELETE, TRUNCATE ON ""PricePushes"" FROM pricepred_app;
                        REVOKE DELETE, TRUNCATE ON ""DynamicsSyncRuns"" FROM pricepred_app;
                    END IF;
                END
                $$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DynamicsSyncRuns");

            migrationBuilder.DropTable(
                name: "PricePushes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AuditLog_Source",
                table: "AuditLog");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AuditLog_Source",
                table: "AuditLog",
                sql: "\"Source\" IN ('Model', 'GuardrailSystem', 'Manager')");
        }
    }
}
