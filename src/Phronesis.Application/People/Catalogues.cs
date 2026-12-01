using System.Collections.Frozen;

namespace Phronesis.Application.People;

public sealed record County(int Code, string Name);

/// <summary>Kenya's 47 counties with their official codes (Constitution of Kenya 2010, First Schedule).</summary>
public static class Counties
{
    public static readonly IReadOnlyList<County> All =
    [
        new(1, "Mombasa"), new(2, "Kwale"), new(3, "Kilifi"), new(4, "Tana River"), new(5, "Lamu"),
        new(6, "Taita-Taveta"), new(7, "Garissa"), new(8, "Wajir"), new(9, "Mandera"), new(10, "Marsabit"),
        new(11, "Isiolo"), new(12, "Meru"), new(13, "Tharaka-Nithi"), new(14, "Embu"), new(15, "Kitui"),
        new(16, "Machakos"), new(17, "Makueni"), new(18, "Nyandarua"), new(19, "Nyeri"), new(20, "Kirinyaga"),
        new(21, "Murang'a"), new(22, "Kiambu"), new(23, "Turkana"), new(24, "West Pokot"), new(25, "Samburu"),
        new(26, "Trans Nzoia"), new(27, "Uasin Gishu"), new(28, "Elgeyo-Marakwet"), new(29, "Nandi"), new(30, "Baringo"),
        new(31, "Laikipia"), new(32, "Nakuru"), new(33, "Narok"), new(34, "Kajiado"), new(35, "Kericho"),
        new(36, "Bomet"), new(37, "Kakamega"), new(38, "Vihiga"), new(39, "Bungoma"), new(40, "Busia"),
        new(41, "Siaya"), new(42, "Kisumu"), new(43, "Homa Bay"), new(44, "Migori"), new(45, "Kisii"),
        new(46, "Nyamira"), new(47, "Nairobi City"),
    ];

    private static readonly FrozenDictionary<int, County> ByCode = All.ToFrozenDictionary(c => c.Code);

    public static County? Find(int code) => ByCode.GetValueOrDefault(code);
}

public enum SchoolLevel
{
    /// <summary>Grades 7–9.</summary>
    JuniorSchool,

    /// <summary>Grades 10–12.</summary>
    SeniorSchool,
}

public sealed record GradeDefinition(int Number, string Name, SchoolLevel Level);

/// <param name="Code">Stable identifier. Phase 4's imported taxonomy keeps these codes (D-021).</param>
public sealed record SubjectDefinition(string Code, string Name, IReadOnlyList<int> Grades);

/// <summary>
/// Grades and subjects until Phase 4 imports the full CBC taxonomy Phronesis supplies (D-021). Junior School
/// follows the rationalised learning areas; Senior School lists the core subjects and common pathway subjects.
/// </summary>
public static class CurriculumCatalogue
{
    private static readonly int[] Junior = [7, 8, 9];
    private static readonly int[] Senior = [10, 11, 12];
    private static readonly int[] AllGrades = [7, 8, 9, 10, 11, 12];

    public static readonly IReadOnlyList<GradeDefinition> Grades =
    [
        new(7, "Grade 7", SchoolLevel.JuniorSchool),
        new(8, "Grade 8", SchoolLevel.JuniorSchool),
        new(9, "Grade 9", SchoolLevel.JuniorSchool),
        new(10, "Grade 10", SchoolLevel.SeniorSchool),
        new(11, "Grade 11", SchoolLevel.SeniorSchool),
        new(12, "Grade 12", SchoolLevel.SeniorSchool),
    ];

    public static readonly IReadOnlyList<SubjectDefinition> Subjects =
    [
        new("english", "English", AllGrades),
        new("kiswahili", "Kiswahili", AllGrades),
        new("kenyan_sign_language", "Kenyan Sign Language", AllGrades),
        new("mathematics", "Mathematics", Junior),
        new("integrated_science", "Integrated Science", Junior),
        new("social_studies", "Social Studies", Junior),
        new("pre_technical_studies", "Pre-Technical Studies", Junior),
        new("agriculture_and_nutrition", "Agriculture and Nutrition", Junior),
        new("creative_arts_and_sports", "Creative Arts and Sports", Junior),
        new("christian_religious_education", "Christian Religious Education", AllGrades),
        new("islamic_religious_education", "Islamic Religious Education", AllGrades),
        new("hindu_religious_education", "Hindu Religious Education", AllGrades),
        new("core_mathematics", "Core Mathematics", Senior),
        new("essential_mathematics", "Essential Mathematics", Senior),
        new("community_service_learning", "Community Service Learning", Senior),
        new("physical_education", "Physical Education", Senior),
        new("biology", "Biology", Senior),
        new("chemistry", "Chemistry", Senior),
        new("physics", "Physics", Senior),
        new("computer_studies", "Computer Studies", Senior),
        new("agriculture", "Agriculture", Senior),
        new("business_studies", "Business Studies", Senior),
        new("history_and_citizenship", "History and Citizenship", Senior),
        new("geography", "Geography", Senior),
        new("literature_in_english", "Literature in English", Senior),
        new("fasihi_ya_kiswahili", "Fasihi ya Kiswahili", Senior),
        new("home_science", "Home Science", Senior),
    ];

    private static readonly FrozenDictionary<string, SubjectDefinition> ByCode = Subjects.ToFrozenDictionary(s => s.Code, StringComparer.Ordinal);

    public static GradeDefinition? FindGrade(int number) => Grades.FirstOrDefault(g => g.Number == number);

    public static SubjectDefinition? FindSubject(string code) => ByCode.GetValueOrDefault(code);

    public static IEnumerable<SubjectDefinition> SubjectsFor(int grade) => Subjects.Where(s => s.Grades.Contains(grade));
}
