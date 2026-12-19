using System.Text.Json;
using System.Text.RegularExpressions;

namespace SearXSharp.Engines;

/// <summary>
/// Extracts the SvelteKit data payload Brave embeds in its pages.
/// Based on SearXNG's <c>brave.py extract_json_data()</c> and <c>js_obj_str_to_json_str()</c>.
/// </summary>
internal static class BravePayload
{
    private static readonly Regex _iifeRe = new(
        @"\(function\s*\((?<params>[^)]*)\)\s*\{\s*return\s*(?<body>\{)",
        RegexOptions.Compiled);

    private static readonly Regex _escapeRe = new(@"\\(.)", RegexOptions.Compiled);
    private static readonly Regex _quoteKeysRe = new(@"([\{\s,])([\$_\w][\$_\w0-9]*)(:)", RegexOptions.Compiled);
    private static readonly Regex _voidRe = new(@"void\s+[0-9]+|void\s*\([0-9]+\)|undefined", RegexOptions.Compiled);
    private static readonly Regex _decimalRe = new(@"([\[,:])\s*(-?)\s*([0-9_]*)\.([0-9_]*)", RegexOptions.Compiled);
    private static readonly Regex _decimal2Re = new(@"([\[,:])\s*(-?)\s*([0-9_]+)", RegexOptions.Compiled);
    private static readonly Regex _extraCommaRe = new(@"\s*,\s*([\]\}])", RegexOptions.Compiled);

    /// <summary>
    /// Extracts the payload after the <c>data: [</c> marker, converts the JavaScript object
    /// literals to JSON and parses it.
    /// </summary>
    public static JsonDocument ExtractJsonData(string text)
    {
        const string marker = "data: [";
        var start = text.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0)
            throw new FormatException("Brave data payload not found");

        var arrayStart = start + marker.Length - 1;
        var arrayEnd = FindMatchingBracket(text, arrayStart, '[', ']');
        var dataSrc = text[(arrayStart + 1)..arrayEnd];

        var objects = new List<string>();
        var pos = 0;
        while (pos < dataSrc.Length)
        {
            while (pos < dataSrc.Length && " \t\n\r,".IndexOf(dataSrc[pos]) >= 0)
                pos++;
            if (pos >= dataSrc.Length)
                break;

            var iife = _iifeRe.Match(dataSrc, pos);
            if (iife.Success && iife.Index == pos)
            {
                var (objStr, nextPos) = ExtractIifeObject(dataSrc, iife);
                objects.Add(objStr);
                pos = nextPos;
                while (pos < dataSrc.Length && " \t\n\r)".IndexOf(dataSrc[pos]) >= 0)
                    pos++;
                continue;
            }

            if (dataSrc[pos] == '{')
            {
                var objEnd = FindMatchingBracket(dataSrc, pos, '{', '}');
                objects.Add(dataSrc[pos..(objEnd + 1)]);
                pos = objEnd + 1;
                continue;
            }

            throw new FormatException($"Unexpected token in Brave data array at {pos}");
        }

        if (objects.Count == 0)
            throw new FormatException("No data objects found inside Brave payload");

        var combined = "{\"data\":[" + string.Join(",", objects) + "]}";
        var json = JsObjStrToJsonStr(combined);
        return JsonDocument.Parse(json);
    }

    /// <summary>
    /// Extracts the object literal of an IIFE element and substitutes the call arguments for the identifiers.
    /// Based on SearXNG's <c>extract_iife_object()</c>.
    /// </summary>
    private static (string Object, int NextPos) ExtractIifeObject(string dataSrc, Match match)
    {
        var bodyStart = match.Groups["body"].Index;
        var bodyEnd = FindMatchingBracket(dataSrc, bodyStart, '{', '}');
        var objStr = dataSrc[bodyStart..(bodyEnd + 1)];

        var callStart = dataSrc.IndexOf('(', bodyEnd);
        if (callStart < 0)
            throw new FormatException("IIFE missing call arguments");
        var callEnd = FindMatchingBracket(dataSrc, callStart, '(', ')');

        var args = JsSplitArgs(dataSrc[(callStart + 1)..callEnd]);
        var paramNames = match.Groups["params"].Value.Split(',')
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();

        var mapping = new Dictionary<string, string>();
        for (var i = 0; i < Math.Min(paramNames.Count, args.Count); i++)
            mapping[paramNames[i]] = args[i];

        var variables = JsFindVariablePositions(objStr);
        for (var i = variables.Count - 1; i >= 0; i--)
        {
            var (name, position) = variables[i];
            if (mapping.TryGetValue(name, out var value))
                objStr = objStr[..position] + value + objStr[(position + name.Length)..];
        }

        return (objStr, callEnd + 1);
    }

    /// <summary>
    /// Converts a JavaScript object literal string into valid JSON.
    /// Based on SearXNG's <c>js_obj_str_to_json_str()</c>.
    /// </summary>
    private static string JsObjStrToJsonStr(string jsObjStr)
    {
        var parts = Regex.Split(jsObjStr, @"([""'`])");
        string? inString = null;
        var backslashJustBefore = false;

        for (var i = 0; i < parts.Length; i++)
        {
            var p = parts[i];
            if (p == inString && !backslashJustBefore)
            {
                inString = null;
                parts[i] = "\"";
            }
            else if (inString != null)
            {
                p = p.Replace(':', '\u0001');
                p = _escapeRe.Replace(p, ProcessEscape);
                if (inString == "'")
                    p = p.Replace("\"", "\\\"");
                parts[i] = p;

                if (backslashJustBefore && p.StartsWith('\''))
                {
                    var prev = parts[i - 1];
                    var numBackslashes = prev.Length - prev.TrimEnd('\\').Length;
                    if (numBackslashes % 2 == 1)
                        parts[i - 1] = prev[..^1];
                }
            }
            else if (p is "\"" or "'" or "`")
            {
                inString = p;
                parts[i] = "\"";
            }
            else if (inString == null)
            {
                p = _voidRe.Replace(p, "null");
                p = _decimalRe.Replace(p, JsDecimal);
                p = _decimal2Re.Replace(p, JsDecimal2);
                p = _extraCommaRe.Replace(p, "$1");
                parts[i] = p;
            }

            backslashJustBefore = p.Length > 0 && p[^1] == '\\';
        }

        var s = string.Concat(parts);
        s = _quoteKeysRe.Replace(s, "$1\"$2\"$3");
        s = s.Replace('\u0001', ':');
        return s.Trim();
    }

    /// <summary>
    /// Converts a JavaScript escape sequence to a JSON one.
    /// </summary>
    private static string ProcessEscape(Match match)
    {
        var escape = match.Groups[1].Value;
        if (escape.Length == 0) return string.Empty;
        var c = escape[0];
        if ("\"\\bfnrtu".Contains(c))
            return "\\" + escape;
        if (c == 'x')
            return "\\u00";
        if (c == '\n')
            return string.Empty;
        return escape;
    }

    /// <summary>
    /// Fixes a JavaScript decimal like <c>.5</c> or <c>5.</c> into JSON.
    /// </summary>
    private static string JsDecimal(Match match)
    {
        var integer = match.Groups[3].Value.Replace("_", "");
        var fraction = match.Groups[4].Value.Replace("_", "");
        if (integer.Length == 0) integer = "0";
        if (fraction.Length == 0) fraction = "0";
        return match.Groups[1].Value + match.Groups[2].Value + integer + "." + fraction;
    }

    /// <summary>
    /// Removes the underscore separators from a JavaScript number.
    /// </summary>
    private static string JsDecimal2(Match match)
    {
        return match.Groups[1].Value + match.Groups[2].Value + match.Groups[3].Value.Replace("_", "");
    }

    /// <summary>
    /// Finds the matching closing bracket, ignoring brackets inside string literals.
    /// </summary>
    private static int FindMatchingBracket(string text, int start, char openChar, char closeChar)
    {
        var depth = 0;
        string? inString = null;
        var escape = false;

        for (var i = start; i < text.Length; i++)
        {
            var c = text[i];
            if (inString != null)
            {
                if (escape)
                    escape = false;
                else if (c == '\\')
                    escape = true;
                else if (c == inString[0])
                    inString = null;
            }
            else if (c is '"' or '\'' or '`')
            {
                inString = c.ToString();
            }
            else if (c == openChar)
            {
                depth++;
            }
            else if (c == closeChar)
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }

        throw new FormatException($"Unbalanced {openChar}{closeChar} starting at {start}");
    }

    /// <summary>
    /// Splits a JavaScript argument list, respecting strings and nested brackets.
    /// </summary>
    private static List<string> JsSplitArgs(string argsStr)
    {
        var args = new List<string>();
        var lastPos = 0;
        string? inString = null;
        var escape = false;
        var depth = 0;

        var text = argsStr + ",";
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inString != null)
            {
                if (escape)
                    escape = false;
                else if (c == '\\')
                    escape = true;
                else if (c == inString[0])
                    inString = null;
            }
            else if (c is '"' or '\'' or '`')
            {
                inString = c.ToString();
            }
            else if (c is '(' or '[' or '{')
            {
                depth++;
            }
            else if (c is ')' or ']' or '}')
            {
                depth--;
            }
            else if (c == ',' && depth == 0)
            {
                var item = argsStr[lastPos..i].Trim();
                if (item.Length > 0)
                    args.Add(item);
                lastPos = i + 1;
            }
        }

        return args;
    }

    /// <summary>
    /// Finds identifiers referenced as values in a JavaScript object literal.
    /// Based on SearXNG's <c>js_find_variable_positions()</c>.
    /// </summary>
    private static List<(string Name, int Position)> JsFindVariablePositions(string jsObj)
    {
        var matches = new List<(string Name, int Position)>();
        string? inString = null;
        var inEscape = false;
        var inFlatArray = false;
        var inValue = false;
        (string Name, int Position)? currentVar = null;

        for (var pos = 0; pos < jsObj.Length; pos++)
        {
            var c = jsObj[pos];
            if (inString != null)
            {
                if (inEscape)
                    inEscape = false;
                else if (c == '\\')
                    inEscape = true;
                else if (c == inString[0])
                    inString = null;
            }
            else if (c is '\'' or '"' or '`')
            {
                inString = c.ToString();
            }
            else if (c == ':')
            {
                inValue = true;
            }
            else if (c is ',' or '{' or '}' or '[' or ']')
            {
                if (c == '[')
                    inFlatArray = true;
                else if (c != ',')
                    inFlatArray = false;
                inValue = inFlatArray;

                if (currentVar is { } variable)
                {
                    if (variable.Name is not ("void0" or "true" or "false" or "null" or "undefined"))
                        matches.Add(variable);
                    currentVar = null;
                }
            }
            else if (inValue)
            {
                if (currentVar.HasValue && (char.IsAsciiLetterOrDigit(c) || c == '_' || c == '$'))
                {
                    currentVar = (currentVar.Value.Name + c, currentVar.Value.Position);
                }
                else if (char.IsAsciiLetter(c) || c == '_' || c == '$')
                {
                    currentVar = (c.ToString(), pos);
                }
            }
        }

        return matches;
    }
}
