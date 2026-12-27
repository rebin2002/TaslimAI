using System.Text;
using System.Text.RegularExpressions;

namespace Taslim.Api.Movies;

// This classifier is deliberately local. Never price a second AI call to classify a shot.
// Use structured dialogue first. Only look at the current shot, never the entire screenplay.
internal static class MovieSceneRouting
{
    public static readonly string[] Kinds = ["dialogue","performance","action","landscape","product","general"];

    private static Regex Terms(string alternatives) => new(
        @"(?<![\p{L}\p{N}])(?:" + alternatives + @")(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200));

    private static readonly Regex Silent = Terms("no (?:spoken )?(?:speech|dialogue|talking)|without (?:speech|dialogue)|silent|بدون حوار|بێ دیالۆگ");
    private static readonly Regex Speaking = Terms("dialogue|dialog|asks|answers|speaks?|says?|talking|whispers?|replies|conversation|phone call|lip sync|interview|speaking|حوار|يتحدث|تتحدث|يتكلم|يقول|تقول|يحچي|تحچي|دەڵێت|دەڵێ|قسە|گفتوگۆ|دیالۆگ|dialogo|diálogo|parle|habla|konuşuyor|gespräch");
    private static readonly Regex Product = Terms("product|commercial|advert(?:ising|isement)?|packshot|brand|luxury|إعلان|اعلان|منتج|بەرهەم|ڕیکلام|publicité|producto|werbung");
    private static readonly Regex Action = Terms("action|avalanche|explosion|chase|chases|chasing|fight|fights|fighting|running|speeding|driving|car race|stunt|battle|سريع|مطاردة|قتال|انفجار|شەڕ|ڕاکردن|ئۆتۆمبێل|pelea|poursuite");
    private static readonly Regex Emotion = Terms("emotional|tearful|tears|crying|cries|smiles?|reaction|portrait|reunion|face|eyes|حزين|وجه|تبكي|يبكي|ڕووخسار|فرمێسک|گریان|پێکەنین|visage|rostro");
    private static readonly Regex Close = Terms("close[ -]?up|extreme close[ -]?up|لقطة قريبة|کلۆزئەپ|gros plan|primer plano");
    private static readonly Regex Vista = Terms("aerial|drone|panorama|landscape|establishing|skyline|wide shot|sunset|mountains?|طبيعة|منظر|جوية|غروب|دیمەن|خۆرئاوابوون|چیا|paysage|paisaje");

    public static string Classify(string? text, bool dialogue = false, bool person = false)
    {
        if (dialogue) return "dialogue";
        var s = (text ?? "").Normalize(NormalizationForm.FormKC);
        if (!Silent.IsMatch(s) && (Speaking.IsMatch(s) || s.Contains("对话") || s.Contains("说话"))) return "dialogue";
        if (Product.IsMatch(s) || s.Contains("产品") || s.Contains("广告")) return "product";
        if (Emotion.IsMatch(s) || s.Contains("表情") || s.Contains("哭泣")) return "performance";
        if (Action.IsMatch(s) || s.Contains("追逐") || s.Contains("打斗")) return "action";
        if (Vista.IsMatch(s) || s.Contains("航拍") || s.Contains("风景")) return "landscape";
        if (person || Close.IsMatch(s) || s.Contains("特写")) return "performance";
        return "general";
    }

    public static string Shot(MovieShot shot, SpeechReview speech) => Classify(
        string.Join(" ", shot.Description, shot.Purpose, shot.Subjects, shot.CameraAndFraming, shot.CameraMotion),
        speech.Recorded || !string.IsNullOrWhiteSpace(shot.Dialogue),
        MovieShotReadiness.ParseSubjectCharacterIds(shot.SubjectCharacterIdsJson).Count > 0);

    public static bool Valid(Dictionary<string,string>? models) => models is null ||
        models.Count <= Kinds.Length && models.All(pair => Kinds.Contains(pair.Key)
            && MovieOutputProfile.ByRoute(pair.Value) != null);
}
