using System.Text;
using System.Text.RegularExpressions;

namespace NuGetExplorer.Extensions;

public static class TypeNameExtensions
{
    private static readonly Dictionary<string, string> TypeAliases = new()
    {
        { "System.String", "string" },
        { "System.Int32", "int" },
        { "System.Int64", "long" },
        { "System.Boolean", "bool" },
        { "System.Double", "double" },
        { "System.Decimal", "decimal" },
        { "System.Single", "float" },
        { "System.Byte", "byte" },
        { "System.SByte", "sbyte" },
        { "System.Int16", "short" },
        { "System.UInt16", "ushort" },
        { "System.UInt32", "uint" },
        { "System.UInt64", "ulong" },
        { "System.Char", "char" },
        { "System.Object", "object" },
        { "System.Void", "void" }
    };

    public static string SimplifyTypeName(this string fullTypeName)
    {
        if (string.IsNullOrEmpty(fullTypeName))
        {
            return "void";
        }

        // CLR FullName/Name convention separates an outer and nested type with '+'
        // (e.g. "Tomlyn.Model.TomlTable+Enumerator"). Render it the way C# source does,
        // with '.', so results read like real code instead of IL metadata.
        fullTypeName = fullTypeName.Replace('+', '.');

        if (fullTypeName.Contains("System.Nullable`1"))
        {
            var match = Regex.Match(fullTypeName, @"System\.Nullable`1\[\[([^,]+),");
            if (match.Success)
            {
                var innerType = SimplifyTypeName(match.Groups[1].Value);
                return $"{innerType}?";
            }
        }

        var genericMatch = Regex.Match(fullTypeName, @"^([^`\[]+)`(\d+)\[\[(.+)\]\]$");
        if (genericMatch.Success)
        {
            var baseType = genericMatch.Groups[1].Value;
            var genericArgs = genericMatch.Groups[3].Value;
            var args = SplitGenericArguments(genericArgs);
            var simplifiedArgs = args.Select(SimplifyTypeName).ToList();
            var shortBaseType = baseType.Split('.').Last();

            return shortBaseType switch
            {
                "List" when simplifiedArgs.Count == 1 => $"List<{simplifiedArgs[0]}>",
                "Dictionary" when simplifiedArgs.Count == 2 => $"Dictionary<{simplifiedArgs[0]}, {simplifiedArgs[1]}>",
                "IEnumerable" when simplifiedArgs.Count == 1 => $"IEnumerable<{simplifiedArgs[0]}>",
                "Task" when simplifiedArgs.Count == 1 => $"Task<{simplifiedArgs[0]}>",
                _ => $"{shortBaseType}<{string.Join(", ", simplifiedArgs)}>"
            };
        }

        // Open/unbound generic: reflection's Type.FullName is null for any type that still
        // contains generic parameters — a generic type definition itself ("SyntaxList`1"),
        // or a member belonging to one — so callers fall back to Type.Name, which keeps the
        // bare CLR arity suffix with no argument info to recover. Bare "Foo`1" is unreadable
        // and actively misleading (looks like a malformed name, not a generic type), so render
        // it the way the C# generic type definition itself reads: "Foo<T>".
        var openGenericMatch = Regex.Match(fullTypeName, @"^([^`\[,]+)`(\d+)$");
        if (openGenericMatch.Success)
        {
            var baseType = openGenericMatch.Groups[1].Value.Split('.').Last();
            var arity = int.Parse(openGenericMatch.Groups[2].Value);
            return $"{baseType}<{string.Join(", ", GenericPlaceholders(arity))}>";
        }

        var typeWithoutAssembly = fullTypeName.Split(',')[0].Trim();

        if (TypeAliases.TryGetValue(typeWithoutAssembly, out var alias))
        {
            return alias;
        }

        var simpleName = typeWithoutAssembly.Split('.').Last();

        // A trailing segment can still carry its own arity suffix after the '+'→'.'
        // normalisation above (e.g. "Outer.Inner`1") without the whole string matching
        // either generic branch — catch it here rather than leaking a raw backtick.
        var trailingArity = Regex.Match(simpleName, @"^([^`]+)`(\d+)$");
        if (trailingArity.Success)
        {
            var arity = int.Parse(trailingArity.Groups[2].Value);
            return $"{trailingArity.Groups[1].Value}<{string.Join(", ", GenericPlaceholders(arity))}>";
        }

        return simpleName;
    }

    /// <summary>
    /// Placeholder names for an open generic's type parameters. Reflection's Type.Name only
    /// gives real parameter names (T, TResult, ...) when working from the live Type object;
    /// working from a string (as every caller here does), T/U/V/W is the best available signal
    /// and matches the convention used in generic type definitions with a handful of parameters.
    /// </summary>
    private static IEnumerable<string> GenericPlaceholders(int arity)
    {
        var letters = new[] { "T", "U", "V", "W" };
        for (var i = 0; i < arity; i++)
        {
            yield return i < letters.Length ? letters[i] : $"T{i + 1}";
        }
    }

    private static List<string> SplitGenericArguments(string genericArgs)
    {
        var result = new List<string>();
        var current = new StringBuilder();
        var bracketDepth = 0;

        foreach (var ch in genericArgs)
        {
            switch (ch)
            {
                case '[':
                    bracketDepth++;
                    if (bracketDepth > 1)
                        current.Append(ch);
                    break;
                case ']':
                    bracketDepth--;
                    if (bracketDepth > 0)
                        current.Append(ch);
                    break;
                case ',' when bracketDepth == 1:
                    var arg = ExtractArgument(current.ToString());
                    result.Add(arg);
                    current.Clear();
                    break;
                default:
                    current.Append(ch);
                    break;
            }
        }

        if (current.Length > 0)
        {
            result.Add(ExtractArgument(current.ToString()));
        }

        return result;
    }

    private static string ExtractArgument(string arg)
    {
        arg = arg.Trim();
        if (arg.StartsWith("[") && arg.EndsWith("]"))
        {
            arg = arg.Substring(1, arg.Length - 2);
        }
        return arg;
    }
}
