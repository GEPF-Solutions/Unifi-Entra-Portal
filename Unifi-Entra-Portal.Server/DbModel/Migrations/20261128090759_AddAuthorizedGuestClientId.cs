using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Unifi_Entra_Portal.Server.DbModel.Migrations
{
    /// <inheritdoc />
    public partial class AddAuthorizedGuestClientId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ClientId",
                table: "AuthorizedGuests",
                type: "TEXT",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ClientId",
                table: "AuthorizedGuests");
        }
    }
}
