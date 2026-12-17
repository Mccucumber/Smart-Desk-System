using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AKÇALMASİS.Migrations
{
    /// <inheritdoc />
    public partial class CepDonusSuresi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "BreakReturnOpenedAt",
                table: "Desks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-01",
                column: "BreakReturnOpenedAt",
                value: null);

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-02",
                column: "BreakReturnOpenedAt",
                value: null);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BreakReturnOpenedAt",
                table: "Desks");
        }
    }
}
