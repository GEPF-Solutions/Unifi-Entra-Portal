using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unifi_Entra_Portal.Server.DbModel.Migrations
{
    /// <inheritdoc />
    public partial class AddAuthorizedGuestRevokedAt : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "RevokedAtUtc",
                table: "AuthorizedGuests",
                type: "TEXT",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RevokedAtUtc",
                table: "AuthorizedGuests");
        }
    }
}
