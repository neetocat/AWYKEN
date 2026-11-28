using AWYKEN.Shared.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AWYKEN.Shared.Data.Migrations;

[DbContext(typeof(AwykenDbContext))]
[Migration("20261129120000_AddSubjectTeacherAccess")]
public partial class AddSubjectTeacherAccess : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "SubjectTeacherAccess",
            columns: table => new
            {
                Id = table.Column<int>(type: "int", nullable: false)
                    .Annotation("SqlServer:Identity", "1, 1"),
                ProfileId = table.Column<int>(type: "int", nullable: false),
                ScheduleRecordId = table.Column<int>(type: "int", nullable: false),
                PasswordHash = table.Column<string>(type: "nvarchar(300)", maxLength: 300, nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_SubjectTeacherAccess", x => x.Id);
                table.ForeignKey("FK_SubjectTeacherAccess_Profiles_ProfileId", x => x.ProfileId,
                    "Profiles", "Id", onDelete: ReferentialAction.NoAction);
                table.ForeignKey("FK_SubjectTeacherAccess_Schedule_ScheduleRecordId", x => x.ScheduleRecordId,
                    "Schedule", "Id", onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_SubjectTeacherAccess_ProfileId_ScheduleRecordId",
            table: "SubjectTeacherAccess",
            columns: new[] { "ProfileId", "ScheduleRecordId" },
            unique: true);
        migrationBuilder.CreateIndex(
            name: "IX_SubjectTeacherAccess_ScheduleRecordId",
            table: "SubjectTeacherAccess",
            column: "ScheduleRecordId");
    }

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropTable(name: "SubjectTeacherAccess");
}
