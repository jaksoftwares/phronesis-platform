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
