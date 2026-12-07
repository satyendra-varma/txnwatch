using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TxnWatch.Monitor.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddTraceIds : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "trace_id",
                table: "transactions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "trace_id",
                table: "alerts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "trace_id",
                table: "transactions");

            migrationBuilder.DropColumn(
                name: "trace_id",
                table: "alerts");
        }
    }
}
