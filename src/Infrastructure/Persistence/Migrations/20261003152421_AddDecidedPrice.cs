using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PricePred.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddDecidedPrice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "DecidedPrice",
                table: "PriceRecommendations",
                type: "numeric(18,4)",
                precision: 18,
                scale: 4,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DecidedPrice",
                table: "PriceRecommendations");
        }
    }
}
