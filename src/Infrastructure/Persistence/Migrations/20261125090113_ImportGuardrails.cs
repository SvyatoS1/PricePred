using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PricePred.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class ImportGuardrails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_DynamicsSyncRuns_Counts",
                table: "DynamicsSyncRuns");

            migrationBuilder.AddColumn<int>(
                name: "Adjusted",
                table: "DynamicsSyncRuns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "AdjustmentDetails",
                table: "DynamicsSyncRuns",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_DynamicsSyncRuns_Counts",
                table: "DynamicsSyncRuns",
                sql: "\"Requested\" >= 0 AND \"Received\" >= 0 AND \"Updated\" >= 0 AND \"Skipped\" >= 0 AND \"Missing\" >= 0 AND \"Adjusted\" >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_DynamicsSyncRuns_Counts",
                table: "DynamicsSyncRuns");

            migrationBuilder.DropColumn(
                name: "Adjusted",
                table: "DynamicsSyncRuns");

            migrationBuilder.DropColumn(
                name: "AdjustmentDetails",
                table: "DynamicsSyncRuns");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DynamicsSyncRuns_Counts",
                table: "DynamicsSyncRuns",
                sql: "\"Requested\" >= 0 AND \"Received\" >= 0 AND \"Updated\" >= 0 AND \"Skipped\" >= 0 AND \"Missing\" >= 0");
        }
    }
}
