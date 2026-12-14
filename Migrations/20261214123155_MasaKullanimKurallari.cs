using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AKÇALMASİS.Migrations
{
    /// <inheritdoc />
    public partial class MasaKullanimKurallari : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AbsentSince",
                table: "Desks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "AwaitingReturn",
                table: "Desks",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "BreakStartedAt",
                table: "Desks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReleasedCardUid",
                table: "Desks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-01",
                columns: new[] { "AbsentSince", "AwaitingReturn", "BreakStartedAt", "ReleasedCardUid" },
                values: new object[] { null, false, null, null });

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-02",
                columns: new[] { "AbsentSince", "AwaitingReturn", "BreakStartedAt", "ReleasedCardUid" },
                values: new object[] { null, false, null, null });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AbsentSince",
                table: "Desks");

            migrationBuilder.DropColumn(
                name: "AwaitingReturn",
                table: "Desks");

            migrationBuilder.DropColumn(
                name: "BreakStartedAt",
                table: "Desks");

            migrationBuilder.DropColumn(
                name: "ReleasedCardUid",
                table: "Desks");
        }
    }
}
