using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AKÇALMASİS.Migrations
{
    /// <inheritdoc />
    public partial class MasaKapatma : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "IsClosed",
                table: "Desks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-01",
                column: "IsClosed",
                value: false);

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-02",
                column: "IsClosed",
                value: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "IsClosed",
                table: "Desks");
        }
    }
}
