using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Taslim.Api.Movies;

// Local Foley. Text selects the materials. Only measured movement in the final
// (possibly retimed) picture can trigger audio. Never reuse a provider soundtrack.
internal static class MovieActionAudio
{
    const int Width = 128, Height = 80, Fps = 25, Rate = 24000;
    internal record struct Hit(int Frame, string Kind, double Gain);
    private static readonly (string Kind, Regex Pattern)[] Sounds =
    [
        ("step", Terms(@"\b(run(s|ning)?|ran|walk(s|ing|ed)?|footsteps?|sprint(s|ing)?|jog(s|ging)?|march(es|ing)?|boots?|shoes?)\b|خطو|يركض|تركض|يجري|تجري|يمشي|تمشي|ڕاکرد|ڕادەکا|دەڕوا|هەنگاو|跑|脚步|走路")),
        ("glass", Terms(@"\b(glass|bottle|shatter\w*|ceramic|cup|plate)\b|زجاج|شووشە|شوشە|玻璃|碎裂")),
        ("metal", Terms(@"\b(metal\w*|keys?|coins?|steel|chain|alumin\w*|clang\w*)\b|معدن|حديد|ئاسن|金属|钥匙")),
        ("door", Terms(@"\b(door\w*|slam\w*|gate|drawer|cupboard)\b|باب|دەرگا|门|抽屉")),
        ("wood", Terms(@"\b(wood\w*|knock\w*|hammer\w*|table|desk)\b|خشب|تەختە|木|敲")),
        ("water", Terms(@"\b(splash\w*|water|puddle\w*|pour\w*|waves?)\b|ماء|ئاودا|ئاوە|水|浪")),
        ("cloth", Terms(@"\b(fabric|clothes|cloth|silk|dress|jacket|curtain\w*|paper|rustl\w*)\b|قماش|ملابس|جلوبەرگ|جلە|衣服|布料")),
        ("impact", Terms(@"\b(hit\w*|crash\w*|punch\w*|drop\w*|kick\w*|land(s|ing)?|bounce\w*|clap\w*|fall\w*)\b|ضرب|اصطدام|کەوت|لێدان|撞|落地|拍手"))
    ];

    static Regex Terms(string pattern) => new(pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    internal static string Classify(string directions)
    {
        // Dialogue can mention objects that never appear in the shot.
        var text = Regex.Replace(directions, "[“«「\"][^”»」\"\\n]*[”»」\"]", " ", RegexOptions.NonBacktracking);
        var kinds = Sounds.Select(x => (x.Kind, Match: x.Pattern.Match(text)))
            .Where(x => x.Match.Success).OrderBy(x => x.Match.Index).Select(x => x.Kind).ToList();
        if (kinds.Count > 1) kinds.Remove("impact");
        return kinds.Count == 0 ? "motion" : string.Join(',', kinds.Take(4));
    }

    internal static async Task<string> RenderAsync(FfmpegMovieFinalAssemblyExecutor ffmpeg,
        string picture, decimal seconds, string actions, string directory, CancellationToken ct)
    {
        if (seconds <= 0 || seconds > 7200) throw new MovieFinalAssemblyExecutionException("ASSEMBLY_SOURCE_DURATION_INVALID");
        var path = Path.Combine(directory, Guid.NewGuid().ToString("N"));
        var frames = path + ".gray";
        var pcm = path + ".pcm";
        try
        {
            using var audio = File.Create(pcm);
            // Bound scratch space even when exporting long imported takes.
            for (decimal start = 0; start < seconds; start += 30)
            {
                var duration = Math.Min(30m, seconds - start);
                await ffmpeg.RunFfmpegAsync(["-nostdin","-loglevel","error","-y","-protocol_whitelist","file",
                    "-ss",start.ToString(CultureInfo.InvariantCulture),"-threads","2","-i",picture,
                    "-an","-t",duration.ToString(CultureInfo.InvariantCulture),"-vf",$"fps={Fps},scale={Width}:{Height}:flags=area,format=gray",
                    "-threads","1","-f","rawvideo",frames],ct);
                using var file = File.OpenRead(frames);
                var hits = Detect(file, actions, ct);
                WriteAudio(audio, hits, (int)Math.Round(duration * Rate), ct);
            }
            return pcm;
        }
        finally { File.Delete(frames); }
    }

    internal static List<Hit> Detect(Stream frames, string actions, CancellationToken ct)
    {
        var a = new byte[Width*Height];
        var b = new byte[a.Length];
        var strength = new List<double> { 0 };
        var steps = new List<double> { 0 };
        if (frames.Length < a.Length) return [];
        frames.ReadExactly(a);
        while (frames.Position < frames.Length)
        {
            ct.ThrowIfCancellationRequested();
            frames.ReadExactly(b);
            // Estimate a global translation on a sparse grid so a camera pan
            // does not turn into repeated impacts. Reject changes across cuts.
            int dx = 0, dy = 0, best = int.MaxValue;
            for (int y = -3; y <= 3; y++)
            for (int x = -4; x <= 4; x++)
            {
                int cost = 0;
                for (int j = 5; j < Height-4; j += 6)
                // Stagger grid columns so repeating patterns cannot hide a pan.
                for (int i = 5+(j/6)%6; i < Width-5; i += 6)
                    cost += Math.Min(42, Math.Abs(a[j*Width+i] - b[(j+y)*Width+i+x]));
                cost += Math.Abs(x) + Math.Abs(y);
                if (cost < best) (dx,dy,best) = (x,y,cost);
            }
            int changed = 0, energy = 0, feet = 0;
            for (int y = 4; y < Height-4; y++)
            for (int x = 5; x < Width-5; x++)
            {
                int diff = Math.Abs(a[y*Width+x] - b[(y+dy)*Width+x+dx]);
                if (diff < 18) continue;
                changed++;
                energy += Math.Min(diff, 90);
                if (y > Height * .60) feet += Math.Min(diff,90);
            }
            bool cut = changed > Width*Height*.36;
            strength.Add(cut ? 0 : energy/1000d);
            steps.Add(cut ? 0 : feet/1000d);
            (a,b) = (b,a);
        }
        var kinds = actions.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var hits = new List<Hit>();
        // A landing or closure is usually the deceleration immediately after
        // a motion peak. Keep the strongest transition in each local window.
        void Place(string kind, List<double> signal, int from, int to)
        {
            int gap = kind switch { "step" => 5, "motion" => 14, "door" => 16, _ => 8 };
            double floor = kind switch { "step" => 1.8, "motion" => 13, _ => 3 };
            var candidates = new List<(int Frame,double Score)>();
            for (int i = Math.Max(1,from); i < Math.Min(signal.Count-1,to); i++)
            {
                double v = signal[i], drop = v-signal[i+1];
                if (v < floor || v < signal[i-1] || drop < 0) continue;
                var baseline = Math.Min(signal[Math.Max(i-3,0)],signal[Math.Min(i+3,signal.Count-1)]);
                if (v-baseline < Math.Max(.6,v*.15) && drop < v*.2) continue;
                candidates.Add((drop > v*.3 ? i+1 : i, drop + .45*(v-baseline) + .15*v));
            }
            foreach (var peak in candidates.OrderByDescending(x => x.Score))
            {
                if (hits.Any(h => Math.Abs(h.Frame-peak.Frame) < gap)) continue;
                hits.Add(new(peak.Frame,kind,Math.Clamp(Math.Sqrt(peak.Score/25),.32,1)));
            }
        }
        var objects = kinds.Where(k => k != "step").ToArray();
        for (int i = 0; i < objects.Length; i++)
            Place(objects[i],strength,strength.Count*i/objects.Length,strength.Count*(i+1)/objects.Length);
        if (kinds.Contains("step")) Place("step",steps,0,steps.Count);
        return hits.OrderBy(h => h.Frame).ToList();
    }

    // Short, non-musical transients: a low contact, noisy surface and damped
    // material resonances. Vary each contact, keep headroom for the dialogue.
    static void WriteAudio(Stream dest, List<Hit> hits, int samples, CancellationToken ct)
    {
        var mix = new float[samples];
        var rng = new Random(723);
        foreach (var h in hits)
        {
            ct.ThrowIfCancellationRequested();
            var (low, high, decay, noise, level) = h.Kind switch
            {
                "step" => (88,185,28,.46,.19),
                "metal" => (891,3280,9,.20,.14),
                "glass" => (2445,4145,14,.38,.13),
                "wood" => (244,585,23,.22,.17),
                "door" => (74,190,16,.48,.20),
                "impact" => (63,132,22,.60,.21),
                "water" => (0,0,8,1.0,.13),
                "cloth" => (0,0,14,1.0,.105),
                _ => (0,0,10,1.0,.07)
            };
            var start = h.Frame*(Rate/Fps);
            double pitch = .91 + .18*rng.NextDouble(), smooth = 0, last = 0;
            for (int n = 0; n < Rate*.65 && start+n < samples; n++)
            {
                double t = n/(double)Rate, phase = t*2*Math.PI*pitch;
                var white = 2*rng.NextDouble()-1;
                smooth += (white-smooth)*(h.Kind == "motion" ? .09 : .4);
                double grain = h.Kind switch
                {
                    "glass" or "metal" or "cloth" => (white-last)*.65,
                    "water" => smooth*Math.Sin(phase*43+8*Math.Sin(phase*8)),
                    _ => smooth
                };
                last = white;
                var impulse = Math.Sin(phase*low)*.66 + Math.Sin(phase*high)*.34;
                var attack = Math.Min(1,t*(low == 0 ? 40 : 1300));
                var envelope = attack*Math.Exp(-t*decay);
                mix[start+n] += (float)(level*h.Gain*envelope*((1-noise)*impulse+noise*grain));
            }
        }
        var pcm = new short[samples];
        for (int i = 0; i < samples; i++) pcm[i] = (short)(Math.Clamp(mix[i],-.3,.3)*32767);
        dest.Write(MemoryMarshal.AsBytes(pcm.AsSpan()));
    }
}
