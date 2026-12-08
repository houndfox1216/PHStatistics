using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using PHStatistics.Content;
using PHStatistics.Portal.Services;

namespace PHStatistics.Portal.Test.Services;

// 百世匯出：客戶的百世分校是中正/東安/莊敬(鳳甲已廢校)；其他分校(例如岡山)即使送出了沒有百世學生的人數表，
// 也不能列出、不能被算進總計。「班平均人數」是各校平均值，相加沒有意義，總計列留白。
[TestFixture]
public class ReportExportServicePsSummaryTests {

    private static readonly CourseDepartment Dept = new CourseDepartment { Id = 1, Name = "百世" };
    private static readonly Course Detail = new Course { Id = 100, Name = "一特", Department = Dept };
    private static readonly Course Average = new Course {
        Id = 134, Name = "PS數學班平均人數", Department = Dept,
        IsSum = true, StatisticsType = StatisticsType.DivideBySourceCourses
    };
    private static readonly Course PsjTotal = new Course { Id = 135, Name = "PSJ總人數", Department = Dept, IsSum = true };

    private static StudentPopulationItem Item(Course course, int number) => new() {
        Number = number,
        Class = new Class { CourseId = course.Id, Course = course, Type = ClassType.General }
    };

    private static StudentPopulation Pop(string school, int detail, int average, int psj) => new() {
        School = new School { Name = school, OrdinalPS = school switch { "中正" => 1, "東安" => 2, "莊敬" => 3, _ => null } },
        Items = new List<StudentPopulationItem> { Item(Detail, detail), Item(Average, average), Item(PsjTotal, psj) }
    };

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

    [Test]
    public void TotalRowLeavesClassAverageBlank() {
        var sheet = new NPOI.XSSF.UserModel.XSSFWorkbook().CreateSheet("Sheet1");
        var method = typeof(ReportExportService).GetMethod("BuildSheetPS", BindingFlags.NonPublic | BindingFlags.Static);
        method.Invoke(null, new object[] {
            sheet,
            new List<StudentPopulation> { Pop("中正", 5, 4, 12), Pop("東安", 6, 2, 12) },
            new List<Course> { Detail, Average, PsjTotal }, 115, 22
        });

        var totalRow = sheet.GetRow(4);
        Assert.That(totalRow.GetCell(0).StringCellValue, Is.EqualTo("總計"));
        Assert.That(totalRow.GetCell(1).NumericCellValue, Is.EqualTo(11));
        Assert.That(totalRow.GetCell(2), Is.Null);
        Assert.That(totalRow.GetCell(3).NumericCellValue, Is.EqualTo(24));
    }
}
