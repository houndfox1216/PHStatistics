using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PHStatistics.Migrations
{
    /// <inheritdoc />
    public partial class AddSchoolReportOrdinals : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "OrdinalAfterSchool",
                table: "School",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OrdinalGEPT",
                table: "School",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OrdinalPS",
                table: "School",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OrdinalPSJ",
                table: "School",
                type: "int",
                nullable: true);

            // 百世匯出原本寫死的分校順序，轉為可在分校管理調整的設定值
            migrationBuilder.Sql("UPDATE School SET OrdinalPS = 1 WHERE Name = N'中正'");
            migrationBuilder.Sql("UPDATE School SET OrdinalPS = 2 WHERE Name = N'東安'");
            migrationBuilder.Sql("UPDATE School SET OrdinalPS = 3 WHERE Name = N'莊敬'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "OrdinalAfterSchool",
                table: "School");

            migrationBuilder.DropColumn(
                name: "OrdinalGEPT",
                table: "School");

            migrationBuilder.DropColumn(
                name: "OrdinalPS",
                table: "School");

            migrationBuilder.DropColumn(
                name: "OrdinalPSJ",
                table: "School");
        }
    }
}
