namespace Taslim.Api.AcademicWorkflow;

public static class AcademicDissertationOutline
{
    public static IReadOnlyList<string> Headings(AcademicResearchLevel level, string language)
    {
        var doctoral = level == AcademicResearchLevel.Doctoral;
        return language.Split('-', '_')[0].ToLowerInvariant() switch
        {
            "ar" => doctoral
                ? ["المقدمة", "مراجعة الأدبيات", "الإطار النظري", "منهجية البحث", "تحليل البيانات والنتائج", "المناقشة", "الإسهام الأصيل في المعرفة", "الخاتمة والبحوث المستقبلية"]
                : ["المقدمة", "مراجعة الأدبيات", "المنهجية", "النتائج", "المناقشة", "الخاتمة والتوصيات"],
            "ku" or "ckb" => doctoral
                ? ["پێشەکی", "پێداچوونەوە بە ئەدەبیات", "چوارچێوەی تیۆری", "میتۆدی توێژینەوە", "شیکردنەوەی داتا و ئەنجامەکان", "گفتوگۆ", "بەشداریی ڕەسەن لە زانستدا", "دەرەنجام و توێژینەوەی داهاتوو"]
                : ["پێشەکی", "پێداچوونەوە بە ئەدەبیات", "میتۆدی توێژینەوە", "ئەنجامەکان", "گفتوگۆ", "دەرەنجام و ڕاسپاردەکان"],
            "zh" => doctoral
                ? ["引言", "文献综述", "理论框架", "研究方法", "数据分析与研究结果", "讨论", "原创性贡献", "结论与未来研究"]
                : ["引言", "文献综述", "研究方法", "研究结果", "讨论", "结论与建议"],
            _ => doctoral
                ? ["Introduction", "Literature Review", "Theoretical Framework", "Research Methodology", "Data Analysis and Findings", "Discussion", "Original Contribution to Knowledge", "Conclusion and Future Research"]
                : ["Introduction", "Literature Review", "Methodology", "Findings / Results", "Discussion", "Conclusion and Recommendations"],
        };
    }
}
