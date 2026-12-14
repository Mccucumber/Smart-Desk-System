using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AKÇALMASİS.Migrations
{
    /// <inheritdoc />
    public partial class MolaHakki : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "BreakEndsAt",
                table: "Desks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "BreakQuotaSince",
                table: "Desks",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "BreakReservationId",
                table: "Desks",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "BreakTotalMinutes",
                table: "Desks",
                type: "REAL",
                nullable: true);

            migrationBuilder.AddColumn<double>(
                name: "BreakUsedMinutes",
                table: "Desks",
                type: "REAL",
                nullable: false,
                defaultValue: 0.0);

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-01",
                columns: new[] { "BreakEndsAt", "BreakQuotaSince", "BreakReservationId", "BreakTotalMinutes", "BreakUsedMinutes" },
                values: new object[] { null, null, null, null, 0.0 });

            migrationBuilder.UpdateData(
                table: "Desks",
                keyColumn: "DeskId",
                keyValue: "MASA-02",
                columns: new[] { "BreakEndsAt", "BreakQuotaSince", "BreakReservationId", "BreakTotalMinutes", "BreakUsedMinutes" },
                values: new object[] { null, null, null, null, 0.0 });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "BreakEndsAt",
                table: "Desks");

            migrationBuilder.DropColumn(
                name: "BreakQuotaSince",
                table: "Desks");

            migrationBuilder.DropColumn(
                name: "BreakReservationId",
                table: "Desks");

            migrationBuilder.DropColumn(
                name: "BreakTotalMinutes",
                table: "Desks");

            migrationBuilder.DropColumn(
                name: "BreakUsedMinutes",
                table: "Desks");
        }
    }
}
