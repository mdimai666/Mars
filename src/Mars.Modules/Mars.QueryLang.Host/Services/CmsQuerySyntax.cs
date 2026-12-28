using System.Text.RegularExpressions;
using Mars.Core.Features;
using Mars.SiteEngine.Abstractions.Templators;
using static Mars.Data.Repositories.CmsQueryRepository;

namespace Mars.QueryLang.Host.Services;

internal static partial class CmsQuerySyntax
{
    private const string Identifier = @"[\p{L}_][\p{L}\p{Nd}_]*";
    private const string Field = @"(?<field>" + Identifier + @"(?:\." + Identifier + @")*)";
    private const string StringLiteral = "\"(?:[^\"\\\\]|\\\\.)*\"";
    private const string Value = "(?:" + StringLiteral + "|" + Identifier + @"|-?\d+(?:\.\d+)?[mMdDfFlL]?)";

    [GeneratedRegex(StringLiteral)]
    private static partial Regex QuotedString();

    [GeneratedRegex(@"\A" + Field + @"\s*(?<op>==|!=|>=|<=|>|<)\s*(?<value>" + Value + @")\z")]
    private static partial Regex Comparison();

    [GeneratedRegex(@"\A" + Field + @"\.Contains\(\s*(?<value>" + Value + @")\s*\)\z")]
    private static partial Regex Contains();

    [GeneratedRegex(@"\A" + Value + @"\z")]
    private static partial Regex Operand();

    [GeneratedRegex(@"\A" + Identifier + @"\z")]
    private static partial Regex Name();

    public static Query Parse(string expression, string source, XInterpreter interpreter)
    {
        var filters = new List<Filter>();
        string? sort = null;
        var descending = false;
        int? skip = null;
        int? take = null;
        var result = Result.List;
        var ended = false;

        var masked = QuotedString().Replace(expression, match => new string(' ', match.Length));
        var end = source.Length;
        foreach (var call in TextHelper.ParseChainPair(masked))
        {
            var member = expression[end..call.StartIndex].Trim();
            var method = call.Method.Trim();
            var arg = expression[(call.StartIndex + 1)..call.EndIndex].Trim();
            if (ended || !member.StartsWith('.') || member[1..].Trim() != method || !Name().IsMatch(method))
                throw Unsupported(member);

            switch (method)
            {
                case "Where" when skip is null && take is null:
                    filters.Add(ParseFilter(arg, interpreter));
                    break;
                case "OrderBy" or "OrderByDescending" when sort is null && skip is null && take is null && arg.Length > 0:
                    var (parameter, body) = SplitLambda(arg);
                    sort = FieldName(body, parameter);
                    descending = method == "OrderByDescending";
                    break;
                case "Skip" when skip is null && take is null:
                    skip = ReadPageArgument(arg, interpreter);
                    break;
                case "Take" when take is null:
                    take = ReadPageArgument(arg, interpreter);
                    if (take > 100)
                        throw new ArgumentOutOfRangeException(nameof(expression), "CMS QueryLang Take must be between 0 and 100.");
                    break;
                case "Count" or "Any" when skip is null && take is null:
                case "FirstOrDefault" when arg.Length == 0 || (skip is null && take is null):
                    if (arg.Length > 0)
                        filters.Add(ParseFilter(arg, interpreter));
                    result = method switch { "Count" => Result.Count, "Any" => Result.Any, _ => Result.First };
                    ended = true;
                    break;
                case "ToList" when arg.Length == 0:
                    ended = true;
                    break;
                default:
                    throw Unsupported(method);
            }
            end = call.EndIndex + 1;
        }

        if (expression[end..].Trim().Length > 0)
            throw Unsupported(expression[end..]);

        return new(filters, sort, descending, skip ?? 0, result == Result.First ? Math.Min(take ?? 1, 1) : take ?? 20, result);
    }

    private static Filter ParseFilter(string text, XInterpreter interpreter)
    {
        var (parameter, body) = SplitLambda(text);
        var match = Comparison().Match(body);
        if (!match.Success)
            match = Contains().Match(body);
        if (!match.Success)
            throw Unsupported(text);

        var field = FieldName(match.Groups["field"].Value, parameter);
        var operation = match.Groups["op"].Success ? match.Groups["op"].Value : "Contains";
        return new(field, operation, ReadValue(match.Groups["value"].Value, interpreter));
    }

    private static string FieldName(string text, string parameter)
    {
        var prefix = parameter + ".";
        return text.StartsWith(prefix, StringComparison.Ordinal) ? text[prefix.Length..] : text;
    }

    private static (string Parameter, string Body) SplitLambda(string text)
    {
        var arrow = text.IndexOf("=>", StringComparison.Ordinal);
        if (arrow > 0 && Name().IsMatch(text[..arrow].Trim()))
            return (text[..arrow].Trim(), text[(arrow + 2)..].Trim());
        return (EfStringQuery.DefaultVarName, text);
    }

    private static int ReadPageArgument(string value, XInterpreter interpreter)
        => ReadValue(value, interpreter) is int number && number >= 0
            ? number
            : throw new ArgumentOutOfRangeException(nameof(value), "CMS QueryLang Skip and Take require a non-negative integer.");

    private static object? ReadValue(string value, XInterpreter interpreter)
    {
        if (!Operand().IsMatch(value))
            throw Unsupported(value);
        return interpreter.Get.Eval(value, interpreter.GetParameters());
    }

    private static NotSupportedException Unsupported(string expression)
        => new($"CMS QueryLang does not support this expression or operation: '{expression}'.");
}
