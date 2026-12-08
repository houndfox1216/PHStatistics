using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NPOI.SS.UserModel;
using NUnit.Framework;
using PHStatistics.Content;
using PHStatistics.Portal.Services;

namespace PHStatistics.Portal.Test.Services;

// 百世匯出：版面比照客戶的「PS南區人數統計表」。有填百世順序或有百世學生的分校才列出。
[TestFixture]
public class ReportExportServicePsSummaryTests {

    private static readonly CourseDepartment Elementary = new() { Id = 22, Name = "國小班" };
    private static readonly CourseDepartment Junior = new() { Id = 23, Name = "國中班" };
    private static readonly CourseDepartment Stats = new() { Id = 26, Name = "分析" };

    private static Course C(int id, string name, CourseDepartment dept, bool isSum = false) =>
        new() { Id = id, Name = name, Department = dept, IsSum = isSum };

    private static readonly Course G1 = C(109, "一特", Elementary);
    private static readonly Course G4 = C(115, "四特", Elementary);
    private static readonly Course G7 = C(121, "七資", Junior);
    private static readonly int[] SummaryIds = { 120, 127, 131, 132, 133, 134, 135, 136, 137, 138, 139, 140, 141, 142, 143, 575, 144 };
    private static readonly Dictionary<int, Course> Sums = SummaryIds.ToDictionary(id => id, id => C(id, "課程" + id, Stats, true));

    private static List<Course> Courses => new List<Course> { G1, G4, G7 }.Concat(SummaryIds.Select(id => Sums[id])).ToList();

    private static StudentPopulationItem Item(Course course, int number, int classId = 0) => new() {
        Number = number,
        Class = new Class { Id = classId, CourseId = course.Id, Course = course, Type = ClassType.General }
    };

    private static StudentPopulation Pop(string school, int detail, int average, int psj) => new() {
        School = new School { Name = school, OrdinalPS = school switch { "中正" => 1, "東安" => 2, "莊敬" => 3, _ => null } },
        Items = new List<StudentPopulationItem> { Item(G1, detail), Item(Sums[134], average), Item(Sums[135], psj) }
    };

    private static StudentPopulation Full(string school, (Course course, int number)[] classes, Dictionary<int, int> sums) {
        var items = classes.Select((c, i) => Item(c.course, c.number, i + 1))
            .Concat(sums.Select(s => Item(Sums[s.Key], s.Value))).ToList();
        return new StudentPopulation {
            School = new School { Name = school, Region = new Region { Name = "南區" } },
            WeekDate = new DateTime(2026, 11, 23),
            Items = items
        };
    }

    private static ISheet Build() {
        var sheet = new NPOI.XSSF.UserModel.XSSFWorkbook().CreateSheet("PS");
        var populations = new List<StudentPopulation> {
            Full("中正", new[] { (G1, 1), (G4, 2), (G4, 3), (G7, 4) },
                new() { [120] = 6, [127] = 4, [132] = 10, [133] = 4, [135] = 12, [144] = 22 }),
            Full("東安", new[] { (G4, 7), (G7, 0) },
                new() { [120] = 7, [132] = 7, [133] = 3, [135] = 5, [144] = 12 }),
        };
        var method = typeof(ReportExportService).GetMethod("BuildSheetPS", BindingFlags.NonPublic | BindingFlags.Static);
        method.Invoke(null, new object[] { sheet, populations, Courses, 115, 22 });
        return sheet;
    }

    private static string Text(ISheet s, int row, int col) => s.GetRow(row)?.GetCell(col)?.ToString() ?? "";
    private static string Merged(ISheet s, int row, int col) =>
        s.MergedRegions.FirstOrDefault(m => m.FirstRow == row && m.FirstColumn == col)?.FormatAsString() ?? "";

    [Test]
    public void TitleFollowsCustomerFileWithSaturdayDate() =>
        Assert.That(Text(Build(), 0, 0), Is.EqualTo("百世資優數學+PSJ 南區分校人數一覽表 填表日期: 115年11月28日 (第22週)"));

    [Test]
    public void HeaderNumbersExtraClassesAndUsesCustomerSummaryNames() {
        var sheet = Build();
        var header = Enumerable.Range(0, sheet.GetRow(1).LastCellNum).Select(i => Text(sheet, 1, i)).ToArray();

        Assert.That(header, Is.EqualTo(new[] {
            "分校", "一特", "四特1", "四特2", "七資",
            "數學國小人數", "數學國中人數", "數學高中人數", "數學總人數", "開班數", "平均", "PSJ人數", "PSJ去年同期",
            "數學班ps去年同期", "數學班上週人數", "PSJ上週人數", "ps新生", "ps流失", "本週變更", "累積新生詢問", "總計" }));
    }

    [Test]
    public void SchoolRowPacksClassesLeftAndShowsDecimalAverage() {
        var sheet = Build();

        Assert.That(Text(sheet, 3, 0), Is.EqualTo("東安"));
        Assert.That(Text(sheet, 3, 1), Is.Empty);
        Assert.That(sheet.GetRow(3).GetCell(2).NumericCellValue, Is.EqualTo(7));
        Assert.That(Text(sheet, 3, 4), Is.Empty);
        Assert.That(sheet.GetRow(2).GetCell(10).NumericCellValue, Is.EqualTo(2.5));
        Assert.That(sheet.GetRow(3).GetCell(10).NumericCellValue, Is.EqualTo(7d / 3).Within(0.0001));
        Assert.That(sheet.GetRow(3).GetCell(10).CellStyle.GetDataFormatString(), Is.EqualTo("0.00"));
    }

    [Test]
    public void TotalRowHasMergedGroupTotalsLikeCustomerFile() {
        var sheet = Build();
        const int row = 4;

        Assert.That(Text(sheet, row, 0), Is.EqualTo("總計"));
        Assert.That(sheet.GetRow(row).GetCell(1).NumericCellValue, Is.EqualTo(13));   // 國小班 1+2+3+7
        Assert.That(Merged(sheet, row, 1), Is.EqualTo("B5:D5"));
        Assert.That(sheet.GetRow(row).GetCell(4).NumericCellValue, Is.EqualTo(4));    // 國中班
        Assert.That(Text(sheet, row, 5), Is.EqualTo("PS總計"));
        Assert.That(Merged(sheet, row, 5), Is.EqualTo("F5:H5"));
        Assert.That(sheet.GetRow(row).GetCell(8).NumericCellValue, Is.EqualTo(17));
        Assert.That(Text(sheet, row, 10), Is.EqualTo("PSJ總計"));
        Assert.That(sheet.GetRow(row).GetCell(12).NumericCellValue, Is.EqualTo(17));
        Assert.That(Text(sheet, row, 14), Is.EqualTo("PS+PSJ總計"));
        Assert.That(Merged(sheet, row, 14), Is.EqualTo("O5:S5"));
        Assert.That(sheet.GetRow(row).GetCell(19).NumericCellValue, Is.EqualTo(34));
    }

    private static List<StudentPopulation> Select(params StudentPopulation[] populations) {
        var method = typeof(ReportExportService).GetMethod("SelectPsPopulations", BindingFlags.NonPublic | BindingFlags.Static);
        return (List<StudentPopulation>)method.Invoke(null, new object[] { populations.ToList(), null });
    }

    [Test]
    public void DropsUnlistedSchoolWithoutPsStudentsButKeepsListedOnes() {
        var result = Select(Pop("岡山", 0, 0, 2), Pop("鳳甲", 0, 0, 0), Pop("東安", 0, 0, 0), Pop("中正", 5, 4, 12));

        Assert.That(result.Select(p => p.School.Name), Is.EqualTo(new[] { "中正", "東安" }));
    }

    [Test]
    public void KeepsUnlistedSchoolThatHasPsStudents() {
        var result = Select(Pop("新分校", 3, 3, 0), Pop("中正", 5, 4, 12));

        Assert.That(result.Select(p => p.School.Name), Is.EqualTo(new[] { "中正", "新分校" }));
    }

    [Test]
    public void KeepsSchoolWhenItIsTheOnlyOneRequested() {
        var method = typeof(ReportExportService).GetMethod("SelectPsPopulations", BindingFlags.NonPublic | BindingFlags.Static);
        var result = (List<StudentPopulation>)method.Invoke(null,
            new object[] { new List<StudentPopulation> { Pop("岡山", 0, 0, 2) }, new List<int> { 25 } });

        Assert.That(result.Count, Is.EqualTo(1));
    }

    [Test]
    public void ListedByOrdinalPsNotByName() {
        var added = Pop("新分校", 0, 0, 0);
        added.School.OrdinalPS = 1;
        var unlisted = Pop("中正", 0, 0, 0);
        unlisted.School.OrdinalPS = null;

        var result = Select(Pop("東安", 5, 4, 0), added, unlisted);

        Assert.That(result.Select(p => p.School.Name), Is.EqualTo(new[] { "新分校", "東安" }));
    }
}
