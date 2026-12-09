namespace StudioX.Application.CodeIntelligence;

internal sealed partial class VerilogDocument
{
    internal string[]? DefparamPath(int start)
    {
        int last = Array.FindLastIndex(Tokens, token => token.End <= start);
        int statement = last;
        while (statement >= 0 && Tokens[statement].Text is not ("defparam" or ";"))

        {
            statement--;
        }
        if (statement < 0 || Tokens[statement].Text != "defparam")

        {
            return null;
        }

        var tokens = Tokens[(statement + 1)..(last + 1)].Where(token => !token.Hidden).ToArray();
        int depth = 0;
        int index = 0;
        for (int i = 0; i < tokens.Length; i++)
        {
            var word = tokens[i].Text;
            if (depth == 0 && word == ",")

            {
                index = i + 1;
            }
            else if (word is "(" or "[" or "{")

            {
                depth++;
            }
            else if (word is ")" or "]" or "}")

            {
                depth--;
            }
        }

        // 光标在赋值目标上时，前缀前只能有以点结尾的实例路径。
        // 右侧的表达式继续走普通补全。
        var path = new List<string>();
        while (index < tokens.Length)
        {
            var part = tokens[index++];
            if (!part.Identifier)

            {
                return null;
            }
            while (At(tokens, index).Text == "[")
            {
                if (!SkipGroup(tokens, ref index, "[", "]"))

                {
                    return null;
                }
            }
            if (At(tokens, index++).Text != ".")

            {
                return null;
            }
            path.Add(part.Text);
        }
        return path.ToArray();
    }

    internal IEnumerable<(string Module, string Name)> Instances(Symbol module, Func<string, bool> isModule,
        CancellationToken token)
    {
        var tokens = Tokens.Where(t => t.Offset > module.Name.Offset && t.Offset < module.ScopeEnd && !t.Hidden).ToArray();
        for (int i = 0; i < tokens.Length; i++)
        {
            token.ThrowIfCancellationRequested();
            var type = tokens[i].Text;
            if (!isModule(type))

            {
                continue;
            }
            int next = i + 1;
            if (At(tokens, next).Text == "#")
            {
                next++;
                if (!SkipGroup(tokens, ref next, "(", ")"))

                {
                    continue;
                }
            }
            while (At(tokens, next).Identifier)
            {
                var name = tokens[next++];
                while (At(tokens, next).Text == "[")
                {
                    if (!SkipGroup(tokens, ref next, "[", "]"))

                    {
                        break;
                    }
                }
                if (At(tokens, next).Text != "(")

                {
                    break;
                }
                yield return (type, name.Text);
                if (!SkipGroup(tokens, ref next, "(", ")") || At(tokens, next).Text != ",")

                {
                    break;
                }
                next++;
            }
        }
    }

    private static bool SkipGroup(Token[] tokens, ref int index, string open, string close)
    {
        if (At(tokens, index).Text != open)

        {
            return false;
        }
        int depth = 1;
        for (index++; index < tokens.Length; index++)
        {
            var word = tokens[index].Text;
            if (word == open)

            {
                depth++;
            }
            else if (word == close && --depth == 0)
            {
                index++;
                return true;
            }
        }
        return false;
    }
}
