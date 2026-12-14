using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PricePred.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class EmergencyDeficit : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "EmergencyCeilingMultiplier",
                table: "Products",
                type: "numeric(5,4)",
                precision: 5,
                scale: 4,
                nullable: false,
                defaultValue: 1.5m);

            migrationBuilder.AddColumn<bool>(
                name: "IsEmergencyDeficit",
                table: "Products",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "NewEmergencyCeilingMultiplier",
                table: "ProductRuleChanges",
                type: "numeric(5,4)",
                precision: 5,
                scale: 4,
                nullable: false,
                defaultValue: 1.5m);

            migrationBuilder.AddColumn<bool>(
                name: "NewIsEmergencyDeficit",
                table: "ProductRuleChanges",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<decimal>(
                name: "OldEmergencyCeilingMultiplier",
                table: "ProductRuleChanges",
                type: "numeric(5,4)",
                precision: 5,
                scale: 4,
                nullable: false,
                defaultValue: 1.5m);

            migrationBuilder.AddColumn<bool>(
                name: "OldIsEmergencyDeficit",
                table: "ProductRuleChanges",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Products_EmergencyCeiling",
                table: "Products",
                sql: "\"EmergencyCeilingMultiplier\" >= 1 AND \"EmergencyCeilingMultiplier\" <= 3");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Products_EmergencyCeiling",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "EmergencyCeilingMultiplier",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "IsEmergencyDeficit",
                table: "Products");

            migrationBuilder.DropColumn(
                name: "NewEmergencyCeilingMultiplier",
                table: "ProductRuleChanges");

            migrationBuilder.DropColumn(
                name: "NewIsEmergencyDeficit",
                table: "ProductRuleChanges");

            migrationBuilder.DropColumn(
                name: "OldEmergencyCeilingMultiplier",
                table: "ProductRuleChanges");

            migrationBuilder.DropColumn(
                name: "OldIsEmergencyDeficit",
                table: "ProductRuleChanges");
        }
    }
}
