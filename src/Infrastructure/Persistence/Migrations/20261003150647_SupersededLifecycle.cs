using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PricePred.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class SupersededLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_PriceRecommendations_Undecided",
                table: "PriceRecommendations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PriceRecommendations_Status",
                table: "PriceRecommendations");

            migrationBuilder.AddColumn<string>(
                name: "ConstraintBound",
                table: "PriceRecommendations",
                type: "character varying(10)",
                maxLength: 10,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "UX_PriceRecommendations_AwaitingReview",
                table: "PriceRecommendations",
                column: "ProductId",
                unique: true,
                filter: "\"Status\" IN ('PendingReview', 'SystemAdjusted')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PriceRecommendations_Status",
                table: "PriceRecommendations",
                sql: "\"Status\" IN ('PendingReview', 'Confirmed', 'ManuallyAdjusted', 'SystemAdjusted', 'Superseded')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_PriceRecommendations_AwaitingReview",
                table: "PriceRecommendations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_PriceRecommendations_Status",
                table: "PriceRecommendations");

            migrationBuilder.DropColumn(
                name: "ConstraintBound",
                table: "PriceRecommendations");

            migrationBuilder.CreateIndex(
                name: "UX_PriceRecommendations_Undecided",
                table: "PriceRecommendations",
                column: "ProductId",
                unique: true,
                filter: "\"DecidedAt\" IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_PriceRecommendations_Status",
                table: "PriceRecommendations",
                sql: "\"Status\" IN ('PendingReview', 'Confirmed', 'ManuallyAdjusted', 'SystemAdjusted')");
        }
    }
}
