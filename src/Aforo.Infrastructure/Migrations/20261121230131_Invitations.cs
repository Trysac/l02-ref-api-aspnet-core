using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Aforo.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class Invitations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "Invitations",
                columns: table => new
                {
                    Seq = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    Id = table.Column<string>(type: "TEXT", nullable: true),
                    OrgId = table.Column<string>(type: "TEXT", nullable: false),
                    EmailLower = table.Column<string>(type: "TEXT", nullable: false),
                    Role = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "TEXT", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Invitations", x => x.Seq);
                    table.CheckConstraint("CK_Invitations_Role", "Role IN ('owner', 'staff', 'member')");
                    table.CheckConstraint("CK_Invitations_Status", "Status IN ('pending', 'accepted', 'revoked')");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Invitations_EmailLower",
                table: "Invitations",
                column: "EmailLower");

            migrationBuilder.CreateIndex(
                name: "IX_Invitations_Id",
                table: "Invitations",
                column: "Id",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_Invitations_OrgId_EmailLower",
                table: "Invitations",
                columns: new[] { "OrgId", "EmailLower" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "Invitations");
        }
    }
}
