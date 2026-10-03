using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PricePred.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class StepFiveHardening : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PriceRecommendations_Users_DecidedByUserId",
                table: "PriceRecommendations");

            migrationBuilder.AddColumn<string>(
                name: "GuardrailReason",
                table: "PriceRecommendations",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Users_Role",
                table: "Users",
                sql: "\"Role\" IN ('Administrator', 'PricingManager')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SalesRecords_Price",
                table: "SalesRecords",
                sql: "\"Price\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Products_CurrentPrice",
                table: "Products",
                sql: "\"CurrentPrice\" > 0");

            migrationBuilder.CreateIndex(
                name: "IX_PriceRecommendations_ProductId_CreatedAt",
                table: "PriceRecommendations",
                columns: new[] { "ProductId", "CreatedAt" },
                descending: new[] { false, true });

            migrationBuilder.CreateIndex(
                name: "UX_PriceRecommendations_Undecided",
                table: "PriceRecommendations",
                column: "ProductId",
                unique: true,
                filter: "\"DecidedAt\" IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PriceRecommendations_Price",
                table: "PriceRecommendations",
                sql: "\"RecommendedPrice\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PriceRecommendations_Status",
                table: "PriceRecommendations",
                sql: "\"Status\" IN ('PendingReview', 'Confirmed', 'ManuallyAdjusted', 'SystemAdjusted')");

            migrationBuilder.CreateIndex(
                name: "UX_CompetitorPrices_Observation",
                table: "CompetitorPrices",
                columns: new[] { "ProductId", "CompetitorName", "ObservedAt" },
                unique: true,
                descending: new[] { false, false, true });

            migrationBuilder.AddCheckConstraint(
                name: "CK_CompetitorPrices_Price",
                table: "CompetitorPrices",
                sql: "\"Price\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AuditLog_Prices",
                table: "AuditLog",
                sql: "\"OldPrice\" > 0 AND \"NewPrice\" > 0");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AuditLog_Source",
                table: "AuditLog",
                sql: "\"Source\" IN ('Model', 'GuardrailSystem', 'Manager')");

            migrationBuilder.AddForeignKey(
                name: "FK_PriceRecommendations_Users_DecidedByUserId",
                table: "PriceRecommendations",
                column: "DecidedByUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // The runtime role must not be able to rewrite migration history (it could make the next startup
            // re-run or skip migrations), and the AuditLog restriction is re-asserted here so it is covered by
            // a migration that is easy to find. Both statements are idempotent.
            migrationBuilder.Sql(@"
                DO $$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'pricepred_app') THEN
                        REVOKE ALL ON ""__EFMigrationsHistory"" FROM pricepred_app;
                        REVOKE UPDATE, DELETE, TRUNCATE ON ""AuditLog"" FROM pricepred_app;
                    END IF;
                END
                $$;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_PriceRecommendations_Users_DecidedByUserId",
                table: "PriceRecommendations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Users_Role",
                table: "Users");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SalesRecords_Price",
                table: "SalesRecords");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Products_CurrentPrice",
                table: "Products");

            migrationBuilder.DropIndex(
                name: "IX_PriceRecommendations_ProductId_CreatedAt",
                table: "PriceRecommendations");

            migrationBuilder.DropIndex(
                name: "UX_PriceRecommendations_Undecided",
                table: "PriceRecommendations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PriceRecommendations_Price",
                table: "PriceRecommendations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PriceRecommendations_Status",
                table: "PriceRecommendations");

            migrationBuilder.DropIndex(
                name: "UX_CompetitorPrices_Observation",
                table: "CompetitorPrices");

            migrationBuilder.DropCheckConstraint(
                name: "CK_CompetitorPrices_Price",
                table: "CompetitorPrices");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AuditLog_Prices",
                table: "AuditLog");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AuditLog_Source",
                table: "AuditLog");

            migrationBuilder.DropColumn(
                name: "GuardrailReason",
                table: "PriceRecommendations");

            migrationBuilder.AddForeignKey(
                name: "FK_PriceRecommendations_Users_DecidedByUserId",
                table: "PriceRecommendations",
                column: "DecidedByUserId",
                principalTable: "Users",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }
    }
}
