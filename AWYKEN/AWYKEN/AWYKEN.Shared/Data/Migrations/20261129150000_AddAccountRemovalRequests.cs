using AWYKEN.Shared.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AWYKEN.Shared.Data.Migrations;

[DbContext(typeof(AwykenDbContext))]
[Migration("20261129150000_AddAccountRemovalRequests")]
public partial class AddAccountRemovalRequests : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
        name: "AccountRemovalRequests",
        columns: table => new
        {
            Id = table.Column<int>(type: "int", nullable: false).Annotation("SqlServer:Identity", "1, 1"),
            ProfileId = table.Column<int>(type: "int", nullable: false),
            Email = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
            Reason = table.Column<string>(type: "nvarchar(1000)", maxLength: 1000, nullable: false),
            IdImage = table.Column<byte[]>(type: "varbinary(max)", nullable: true),
            IdImageContentType = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: true),
            Status = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false, defaultValue: "Pending"),
            RequestedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
            ReviewedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
            ReviewedByProfileId = table.Column<int>(type: "int", nullable: true)
        },
        constraints: table => table.PrimaryKey("PK_AccountRemovalRequests", x => x.Id));
        migrationBuilder.CreateIndex(name: "IX_AccountRemovalRequests_Status_RequestedAtUtc", table: "AccountRemovalRequests", columns: new[] { "Status", "RequestedAtUtc" });
    }

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.DropTable(name: "AccountRemovalRequests");
}
