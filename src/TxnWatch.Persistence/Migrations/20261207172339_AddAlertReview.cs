using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TxnWatch.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddAlertReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Hand-edited: EF scaffolds a property rename as DROP + ADD. closed_by was never written (nothing closed
            // alerts before M4; gate G12 counted 0 such rows), but a rename keeps any value regardless.
            migrationBuilder.RenameColumn(
                name: "closed_by",
                table: "alerts",
                newName: "closed_by_name");

            migrationBuilder.AlterColumn<string>(
                name: "closed_by_name",
                table: "alerts",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);

            migrationBuilder.AddColumn<string>(
                name: "close_reason",
                table: "alerts",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "closed_by_oid",
                table: "alerts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "outcome",
                table: "alerts",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_alerts_status_created_at",
                table: "alerts",
                columns: new[] { "status", "created_at" });

            migrationBuilder.AddCheckConstraint(
                name: "ck_alerts_review_fields",
                table: "alerts",
                sql: "(status = 'Open' AND closed_at IS NULL AND closed_by_oid IS NULL AND closed_by_name IS NULL AND outcome IS NULL AND close_reason IS NULL) OR (status = 'Closed' AND closed_at IS NOT NULL AND closed_by_oid IS NOT NULL AND outcome IS NOT NULL AND close_reason IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_alerts_status_created_at",
                table: "alerts");

            migrationBuilder.DropCheckConstraint(
                name: "ck_alerts_review_fields",
                table: "alerts");

            migrationBuilder.DropColumn(
                name: "close_reason",
                table: "alerts");

            migrationBuilder.DropColumn(
                name: "closed_by_oid",
                table: "alerts");

            migrationBuilder.DropColumn(
                name: "outcome",
                table: "alerts");

            migrationBuilder.AlterColumn<string>(
                name: "closed_by_name",
                table: "alerts",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(200)",
                oldMaxLength: 200,
                oldNullable: true);

            migrationBuilder.RenameColumn(
                name: "closed_by_name",
                table: "alerts",
                newName: "closed_by");
        }
    }
}
