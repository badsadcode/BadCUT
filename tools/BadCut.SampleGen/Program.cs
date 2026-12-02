// BadCUT sample generator.
// Generates 100% procedural (therefore freely licensed, CC0) demo media with FFmpeg and builds a
// demo trailer project with BadCUT's own editing API. Usage:
//   dotnet run --project tools/BadCut.SampleGen -- <output-folder> [--render]
using BadCut.Core.Model;
using BadCut.Core.Time;
using BadCut.Export;
using BadCut.Media;
using BadCut.ProjectIO;
using BadCut.Timeline;

// FFmpeg filter expressions need '.' decimals; without this, e.g. a Polish locale emits "261,63".
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;

string outDir = Path.GetFullPath(args.FirstOrDefault(a => !a.StartsWith("--")) ?? "Samples");
bool render = args.Contains("--render");
var tools = FfmpegTools.Locate();
string media = Path.Combine(outDir, "Media");
Directory.CreateDirectory(media);

async Task Gen(string name, params string[] a)
{
    string path = Path.Combine(media, name);
    if (File.Exists(path)) return;
    Console.WriteLine($"  generating {name}");
    var r = await tools.RunFfmpegAsync(new[] { "-v", "error", "-y" }.Concat(a).Append(path));
    if (r.ExitCode != 0) throw new Exception($"{name}: {r.StdErr}");
}

const string V = "-c:v";
string[] H264 = [V, "libx264", "-preset", "medium", "-crf", "26", "-pix_fmt", "yuv420p", "-g", "60"];
Console.WriteLine("Generating procedural sample media (CC0)…");
await Gen("Fractal_Dive.mp4", ["-f", "lavfi", "-i", "mandelbrot=s=1280x720:r=60:end_scale=0.02:end_pts=600", "-t", "8", "-vf", "hue=h=250:s=1.2,eq=contrast=1.1", .. H264]);
await Gen("Aurora_Gradient.mp4", ["-f", "lavfi", "-i", "gradients=s=1280x720:r=60:speed=0.015:c0=0x1b1035:c1=0x6c4cff:c2=0x1fd1a5:c3=0x0b0b1a:n=4", "-t", "7", .. H264]);
await Gen("Life_Simulation.mp4", ["-f", "lavfi", "-i", "life=s=320x180:r=30:mold=20:life_color=0xa58cff:death_color=0x141020:mold_color=0x2a1f55:ratio=0.12", "-t", "6", "-vf", "scale=1280:720:flags=neighbor", .. H264]);
await Gen("Cell_Pattern.mp4", ["-f", "lavfi", "-i", "cellauto=s=640x360:r=30:rule=110:random_fill_ratio=0.4", "-t", "5", "-vf", "scale=1280:720:flags=neighbor,colorchannelmixer=rr=0.55:gg=0.4:bb=1.0,eq=contrast=1.2", .. H264]);
// Music: a slow Am–F–C–G pad with a soft pulse (pure maths, no samples).
string chord(double a, double b, double c) => $"(sin(2*PI*{a}*t)+sin(2*PI*{b}*t)+0.7*sin(2*PI*{c}*t))";
string pad = $"0.13*(if(lt(mod(t,16),4),{chord(220, 261.63, 329.63)},if(lt(mod(t,16),8),{chord(174.61, 220, 261.63)},if(lt(mod(t,16),12),{chord(196, 261.63, 329.63)},{chord(196, 246.94, 293.66)}))))*(0.75+0.25*sin(2*PI*0.5*t))";
await Gen("Ambient_Theme.flac", ["-f", "lavfi", "-i", $"aevalsrc=exprs='{pad}|{pad}':s=48000:d=32", "-af", "aecho=0.8:0.7:120|240:0.35|0.2,afade=t=in:d=2,afade=t=out:st=29:d=3", "-c:a", "flac"]);
await Gen("Whoosh.wav", ["-f", "lavfi", "-i", "anoisesrc=d=1.2:c=pink:a=0.5", "-af", "highpass=f=400,lowpass=f=5000,afade=t=in:d=0.5,afade=t=out:st=0.6:d=0.6", "-ac", "2", "-ar", "48000"]);
await Gen("Logo_Still.png", ["-f", "lavfi", "-i", "gradients=s=1920x1080:c0=0x0e0b1c:c1=0x3b2a7a:n=2:d=1", "-frames:v", "1"]);

Console.WriteLine("Building demo project…");
var p = Project.CreateDefault("Northern Frontier (Demo)");
foreach (var f in Directory.GetFiles(media).Order()) p.Media.Add(await MediaProbe.ProbeAsync(tools, f));
MediaAsset M(string name) => p.Media.First(m => m.Name == name);
var seq = p.ActiveSequence;
Track titles = seq.Tracks[0], overlay = seq.Tracks[1], v1 = seq.Tracks[2], a1 = seq.Tracks[3], music = seq.Tracks[4], sfx = seq.Tracks[5];
long S(double s) => FrameRates.SnapToFrame(Flicks.FromSeconds(s), p.Settings.FrameRate);

var fractal = EditOps.PlaceMedia(p, seq, M("Fractal_Dive.mp4"), 0, v1, null)[0];
EditOps.SetFadeIn(fractal, S(1.5));
fractal.GetOrCreateParam(ParamIds.Scale).SetKeyframe(0, 100, Interpolation.Smooth);
fractal.GetOrCreateParam(ParamIds.Scale).SetKeyframe(S(8), 118);
var aurora = EditOps.PlaceMedia(p, seq, M("Aurora_Gradient.mp4"), S(7), v1, null)[0];           // 1 s crossfade
aurora.GetOrCreateParam(ParamIds.Saturation).Value = 1.25;
var life = EditOps.PlaceMedia(p, seq, M("Life_Simulation.mp4"), S(13), v1, null)[0];             // 1 s crossfade
EditOps.SetSpeed(p, life, 1.5);                                                                    // 6 s -> 4 s
var cells = EditOps.PlaceMedia(p, seq, M("Cell_Pattern.mp4"), S(16.5), v1, null)[0];
cells.GetOrCreateParam(ParamIds.Exposure).Value = -0.2;
cells.GetOrCreateParam(ParamIds.Temperature).Value = -25;
var logo = EditOps.PlaceMedia(p, seq, M("Logo_Still.png"), S(21), v1, null, S(6))[0];
EditOps.SetFadeOut(logo, S(1.5));

// Picture-in-picture overlay with animated position.
var pip = EditOps.PlaceMedia(p, seq, M("Life_Simulation.mp4"), S(8.5), overlay, null)[0];
EditOps.TrimEnd(p, pip, S(12.5));
pip.GetOrCreateParam(ParamIds.Scale).Value = 32;
pip.GetOrCreateParam(ParamIds.PositionX).SetKeyframe(0, 900, Interpolation.Smooth);
pip.GetOrCreateParam(ParamIds.PositionX).SetKeyframe(S(1), 560);
pip.GetOrCreateParam(ParamIds.PositionY).Value = -300;
EditOps.SetFadeIn(pip, S(0.4)); EditOps.SetFadeOut(pip, S(0.4));

Clip Title(string text, double start, double dur, double size, double anchor, string? box = null)
{
    var c = new Clip { Kind = ClipKind.Title, Name = text.Split('\n')[0], Start = S(start), Duration = S(dur), FadeIn = S(0.6), FadeOut = S(0.6),
        Title = new TitleSettings { Text = text, FontSize = size, VerticalAnchor = anchor, BackgroundColor = box, OutlineWidth = box == null ? 0 : 0 } };
    return EditOps.AddClip(seq, titles, c);
}
var main = Title("N O R T H E R N\nF R O N T I E R", 1.5, 5, 120, 0.45);
main.GetOrCreateParam(ParamIds.Scale).SetKeyframe(0, 92, Interpolation.Smooth);
main.GetOrCreateParam(ParamIds.Scale).SetKeyframe(S(5), 100);
Title("A BadCUT demo — made entirely from maths", 9, 3.5, 44, 0.86, "#000000AA");
Title("COMING SOON", 22, 4.5, 110, 0.5);

var theme = EditOps.PlaceMedia(p, seq, M("Ambient_Theme.flac"), 0, null, music)[0];
EditOps.TrimEnd(p, theme, S(27));
EditOps.SetFadeOut(theme, S(3));
music.VolumeDb = -3;
foreach (var t in new[] { 6.6, 12.6, 20.8 })
    EditOps.PlaceMedia(p, seq, M("Whoosh.wav"), S(t), null, sfx);
// Vegas-style loop: drag the last whoosh past the end of its media so it repeats (notches mark the loops).
var lastWhoosh = sfx.Clips.Last();
EditOps.TrimEnd(p, lastWhoosh, lastWhoosh.Start + S(3.4));
sfx.VolumeDb = -8;
_ = a1;

EditOps.AddMarker(seq, S(1.5), "Opening");
EditOps.AddMarker(seq, S(13), "Peak");
EditOps.AddMarker(seq, S(22), "Outro");
seq.Regions.Add(new Region { Name = "Teaser", Start = S(0), End = S(8) });
seq.Regions.Add(new Region { Name = "Ending", Start = S(20), End = S(27) });

string projPath = Path.Combine(outDir, "Northern Frontier (Demo).badcut");
ProjectStore.Save(p, projPath);
Console.WriteLine($"Saved {projPath}  ({Flicks.ToSeconds(seq.Duration):0.0} s, {seq.AllClips.Count()} clips)");

if (render)
{
    Console.WriteLine("Rendering demo trailer…");
    var prof = ExportPresets.Get("YouTube 1080p");
    prof.PreferHardware = false;
    prof.Preset = "veryfast";
    var job = new ExportJob(p, seq.Id, prof, Path.Combine(outDir, "Northern Frontier (Demo).mp4"), 0, seq.Duration) { AllowOverwrite = true };
    var res = await ExportRunner.RunAsync(tools, job, new Progress<ExportProgress>(x => Console.Write($"\r  {x.Fraction:P0}  ")), CancellationToken.None, outDir);
    Console.WriteLine(res.Success ? $"\nRendered {res.OutputPath} ({res.MeasuredDurationSeconds:0.00} s) via {res.EncoderDescription}" : $"\nRender FAILED: {res.Error}\n{res.LogPath}");
    foreach (var w in res.Warnings) Console.WriteLine("  note: " + w);
    return res.Success ? 0 : 1;
}
return 0;
