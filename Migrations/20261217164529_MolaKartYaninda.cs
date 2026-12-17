using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AKÇALMASİS.Migrations
{
    /// <inheritdoc />
    public partial class MolaKartYaninda : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "BreakRequested",
                table: "Desks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "BreakReturning",
                table: "Desks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "SessionCardUid",
                table: "Desks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-01",
                columns: new[] { "BreakRequested", "BreakReturning", "SessionCardUid" },
                values: new object[] { false, false, null });

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-02",
                columns: new[] { "BreakRequested", "BreakReturning", "SessionCardUid" },
                values: new object[] { false, false, null });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BreakRequested",
                table: "Desks");

            migrationBuilder.DropColumn(
                name: "BreakReturning",
                table: "Desks");

            migrationBuilder.DropColumn(
                name: "SessionCardUid",
                table: "Desks");
        }
    }
}
