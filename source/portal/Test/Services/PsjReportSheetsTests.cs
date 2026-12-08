using System;
using System.Collections.Generic;
using System.Linq;
using NPOI.SS.UserModel;
using NPOI.XSSF.UserModel;
using NUnit.Framework;
using PHStatistics.Content;
using PHStatistics.Portal.Services;

namespace PHStatistics.Portal.Test.Services;

// 百倍速匯出比照客戶原檔：總表(每週一個區塊)、北區(直向一校一區塊)、南區(左右兩欄)、總計。
// 區塊 = 12 個年級 + 小計；欄位：年級、數學一對一、數學小組班第一~五班、理化一對一、理化小組班、新生、流失、上週比、總人數。
[TestFixture]
public class PsjReportSheetsTests {

    private static readonly Region South = new() { Name = "南區", Ordinal = 1 };
    private static readonly Region North = new() { Name = "中北區", Ordinal = 2 };

    private static int _classId;

    private static StudentPopulationItem Item(int courseId, int number, ClassType type = ClassType.General) => new() {
        Number = number,
        Class = new Class { Id = ++_classId, CourseId = courseId, Type = type }
    };

    private static StudentPopulation Pop(string school, Region region, int week, params StudentPopulationItem[] items) => new() {
        School = new School { Name = school, Region = region },
        Week = week,
        WeekDate = new DateTime(2026, 11, 23).AddDays(7 * (week - 22)),
        Items = items.ToList()
    };

    // 國二 = 第8個年級(index 7)：數學課程152、理化202、新生545、流失557、上週比533
    private static StudentPopulationItem[] Grade8(int oneOnOne, int[] groups, int science = 0) =>
        new[] { Item(152, oneOnOne, ClassType.Personal), Item(202, science, ClassType.SubGroup) }
            .Concat(groups.Select(n => Item(152, n, ClassType.SubGroup))).ToArray();

    private static XSSFWorkbook Build() {
        var south = new[] { "東安", "莊敬", "瑞祥", "中正", "岡山", "高美館", "河堤" };
        var history = new List<StudentPopulation> {
            Pop("南京", North, 22, Grade8(9, Array.Empty<int>())),
            Pop("南京", North, 23, Grade8(1, new[] { 2, 3 }, 4)
                .Concat(new[] { Item(545, 2), Item(557, 1), Item(533, 1) }).ToArray()),
        };
        history.AddRange(south.Select((name, i) => Pop(name, South, 23, Grade8(i + 1, Array.Empty<int>()))));
        var wb = new XSSFWorkbook();
        PsjReportSheets.Build(wb, history, 115, 23);
        return wb;
    }

    private static string Text(ISheet s, int row, int col) => s.GetRow(row)?.GetCell(col)?.ToString() ?? "";
    private static double Number(ISheet s, int row, int col) => s.GetRow(row).GetCell(col).NumericCellValue;

    // 個別人數表的週日期可能有誤，日期以多數分校的為準
    // 學年週次起始日不一定是週一(115年第2週設定為週六 7/11)
    [Test]
    public void WeekStartingOnSaturdayKeepsThatDay() {
        var pop = Pop("南京", North, 23);
        pop.WeekDate = new DateTime(2026, 7, 11);

        Assert.That(PsjReportSheets.WeekSaturday(new[] { pop }), Is.EqualTo(new DateTime(2026, 7, 11)));
    }

    [Test]
    public void DateFollowsMostSchoolsNotOneOddRecord() {
        var odd = Pop("東安", South, 23);
        odd.WeekDate = odd.WeekDate.AddDays(5);
        var wb = new XSSFWorkbook();

        PsjReportSheets.Build(wb, new List<StudentPopulation> { Pop("南京", North, 23), Pop("內湖", North, 23), odd }, 115, 23);

        Assert.That(Text(wb.GetSheet("總表"), 4, 0), Is.EqualTo("115.12.5"));
    }

    [Test]
    public void SheetsFollowCustomerOrder() {
        var wb = Build();

        Assert.That(Enumerable.Range(0, wb.NumberOfSheets).Select(wb.GetSheetName),
            Is.EqualTo(new[] { "總表", "中北區", "南區", "總計" }));
    }

    [Test]
    public void NorthSheetBlockListsGradesWithEachGroupClassInItsOwnColumn() {
        var s = Build().GetSheet("中北區");

        Assert.That(Text(s, 0, 0), Is.EqualTo("百倍速數理暨自學教室人數統計表－中北區115.12.5"));
        Assert.That(Text(s, 1, 2), Is.EqualTo("數學班"));
        Assert.That(Text(s, 2, 3), Is.EqualTo("小組班"));
        Assert.That(Text(s, 3, 3), Is.EqualTo("第一班"));
        Assert.That(Text(s, 3, 7), Is.EqualTo("第五班"));
        Assert.That(Text(s, 4, 0), Is.EqualTo("南京"));
        Assert.That(Text(s, 11, 1), Is.EqualTo("國二"));
        Assert.That(new[] { Number(s, 11, 2), Number(s, 11, 3), Number(s, 11, 4), Number(s, 11, 9) },
            Is.EqualTo(new double[] { 1, 2, 3, 4 }));
        Assert.That(new[] { Number(s, 11, 10), Number(s, 11, 11), Number(s, 11, 12) }, Is.EqualTo(new double[] { 2, 1, 1 }));
        Assert.That(Text(s, 16, 1), Is.EqualTo("小計"));
        Assert.That(Number(s, 16, 3), Is.EqualTo(2));
        Assert.That(Number(s, 4, 13), Is.EqualTo(10));   // 總人數 = 1+2+3+4
        Assert.That(Text(s, 17, 0), Is.EqualTo("總計"));
        Assert.That(Number(s, 17, 13), Is.EqualTo(10));
    }

    [Test]
    public void SouthSheetFillsLeftColumnThenRightWithTotalLast() {
        var s = Build().GetSheet("南區");
        const int right = 14;

        Assert.That(new[] { 4, 17, 30, 43 }.Select(r => Text(s, r, 0)), Is.EqualTo(new[] { "東安", "莊敬", "瑞祥", "中正" }));
        Assert.That(new[] { 4, 17, 30, 43 }.Select(r => Text(s, r, right)), Is.EqualTo(new[] { "岡山", "高美館", "河堤", "總計" }));
        Assert.That(Number(s, 43, right + 13), Is.EqualTo(28));   // 1+2+...+7
    }

    [Test]
    public void SummarySheetHasRegionAndNationalBlocks() {
        var s = Build().GetSheet("總計");

        Assert.That(new[] { Text(s, 3, 0), Text(s, 16, 0), Text(s, 29, 0) },
            Is.EqualTo(new[] { "南區總計", "中北區總計", "全國總計" }));
        Assert.That(Number(s, 29, 13), Is.EqualTo(38));
    }

    [Test]
    public void HistorySheetStacksOneNationalBlockPerWeek() {
        var s = Build().GetSheet("總表");

        Assert.That(Text(s, 4, 0), Is.EqualTo("115.11.28"));
        Assert.That(Number(s, 4, 13), Is.EqualTo(9));
        Assert.That(Text(s, 17, 0), Is.EqualTo("115.12.5"));
        Assert.That(Number(s, 17, 13), Is.EqualTo(38));
    }
}
