using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Data;

namespace MBlox.Desktop.UI;

public sealed class Words : IValueConverter
{
    private static Dictionary<string,string> Read(string language)
    {
        using var stream = typeof(Words).Assembly.GetManifestResourceStream("MBlox.Desktop.Resources."+language+".json")!;
        return JsonSerializer.Deserialize<Dictionary<string,string>>(stream)!;
    }
    private static readonly Dictionary<string,string> Ru = Read("ru"), En = Read("en");
    private static readonly Dictionary<string,string> Map = Ru.ToDictionary(x=>x.Value,x=>En[x.Key]);
    private static readonly List<(Regex Pattern,string Template)> Formats = BuildFormats();
    private static bool _en;
    public static object Converter { get; } = new Words();
    public static Dictionary<string,string>? English => _en ? Map : null;
    public static void Apply(string language)
    {
        _en = language=="en";
        foreach (var pair in _en ? En : Ru) Application.Current.Resources[pair.Key] = pair.Value;
        Application.Current.Resources["UpdateActionLabel"] = _en ? "Update" : Ru["ServerRefresh"];
    }
    private static List<(Regex,string)> BuildFormats()
    {
        var result=new List<(Regex,string)>();
        foreach(var pair in Map.Where(x=>x.Key.Contains('{')))
        {
            var slots = Regex.Split(pair.Key,@"\{[^}]+\}");
            var pattern = "^"+string.Join("(.+?)",slots.Select(Regex.Escape))+"$";
            int i=0;
            result.Add((new Regex(pattern,RegexOptions.Singleline,TimeSpan.FromMilliseconds(50)),Regex.Replace(pair.Value,@"\{[^}]+\}",_=>"$"+(++i))));
        }
        return result;
    }
    public static string T(string value)
    {
        if (!_en) return value;
        if (Map.TryGetValue(value,out var found)) return found;
        foreach(var (pattern,template) in Formats)
        {
            var match=pattern.Match(value);
            if(match.Success) return match.Result(template);
        }
        return string.Join(" · ",value.Split(" · ").Select(part=>Map.GetValueOrDefault(part,part)));
    }
    public object Convert(object value,Type type,object parameter,CultureInfo culture) =>
        value is string text ? text == "Макс. FPS" ? T("Производительность") : T(text) : value;
    public object ConvertBack(object value,Type type,object parameter,CultureInfo culture) => Binding.DoNothing;
}