using System.Text;
using Lilia.Research.TexIr;

// Launch-bot #318 (8 Dec 2026): a small command line for the title-block PoC.
//   pack <in.tex> <out.texir>       read a .tex into the zip package
//   unpack <in.texir> <out.tex>     write the .tex back from a package
//   show <in.tex>                   print the title block and the findings
//   set-title <in.tex> <title> <out.tex>
//   add-author <in.tex> <name> [affiliation] <out.tex>
//   report <corpus-dir> <out.md>    the corpus report (REPORT.md)
Console.OutputEncoding = Encoding.UTF8;
if (args.Length == 0)
{
    Console.Error.WriteLine("usage: pack | unpack | show | set-title | add-author | report (see Program.cs)");
    return 2;
}

switch (args[0])
{
    case "pack" when args.Length == 3:
        File.WriteAllBytes(args[2], TexIrPackage.Write(TexIrDocument.FromBytes(File.ReadAllBytes(args[1]))));
        return 0;
    case "unpack" when args.Length == 3:
        File.WriteAllBytes(args[2], TexIrPackage.Read(File.ReadAllBytes(args[1])).ToBytes());
        return 0;
    case "show" when args.Length == 2:
    {
        var document = TexIrDocument.FromBytes(File.ReadAllBytes(args[1]));
        Console.WriteLine($"class: {document.DocumentClass ?? "-"}");
        foreach (var e in document.Elements)
        {
            var optional = e.Optional is { } o ? $"[{o}] " : "";
            Console.WriteLine($"  {e.Id} \\{e.Command} lines {e.StartLine}-{e.EndLine}: {optional}{e.Argument}");
        }
        Console.WriteLine($"title: {document.Title}");
        foreach (var a in document.Authors) Console.WriteLine($"author: {a.Name} | {string.Join(" / ", a.Affiliations)}");
        foreach (var f in document.Findings) Console.WriteLine($"{(f.IsBlocking ? "BLOCKS" : "note")}: {f.Message}");
        return 0;
    }
    case "set-title" when args.Length == 4:
        return Save(TexIrDocument.FromBytes(File.ReadAllBytes(args[1])).SetTitle(args[2]), args[3]);
    case "add-author" when args.Length is 4 or 5:
        return Save(TexIrDocument.FromBytes(File.ReadAllBytes(args[1])).AddAuthor(args[2], args.Length == 5 ? args[3] : null), args[^1]);
    case "report" when args.Length == 3:
    {
        var results = Directory.GetFiles(args[1], "*.tex").Order(StringComparer.Ordinal).Select(CorpusReport.Run).ToList();
        File.WriteAllText(args[2], CorpusReport.Markdown(results));
        Console.WriteLine($"{results.Count} files, {results.Count(r => r.TextRoundTrip && r.PackageRoundTrip)} exact round trips → {args[2]}");
        return results.All(r => r.TextRoundTrip && r.PackageRoundTrip && r.SetTitle.TitleOnly && r.AddAuthor.TitleOnly) ? 0 : 1;
    }
    default:
        Console.Error.WriteLine("usage: pack | unpack | show | set-title | add-author | report (see Program.cs)");
        return 2;
}

static int Save(EditResult result, string path)
{
    if (!result.Ok)
    {
        Console.Error.WriteLine("refused: " + result.Refusal);
        return 1;
    }
    File.WriteAllBytes(path, result.Document!.ToBytes());
    return 0;
}
