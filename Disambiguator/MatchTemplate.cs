using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace Disambiguator
{
    internal static class SimpleWildcardMatcher
    {
        internal static bool IsMatch(string value, string pattern)
        {
            if (value == null || pattern == null) return false;

            string regexPattern = Regex.Escape(pattern)
                .Replace("\\*", ".*")
                .Replace("\\?", ".");
            return Regex.IsMatch(value, regexPattern, RegexOptions.IgnoreCase | RegexOptions.Singleline);
        }
    }

    internal enum MatchTagType
    {
        Exe,
        Ctl
    }

    internal sealed class MatchTag
    {
        internal MatchTagType Type { get; private set; }
        internal string Value { get; private set; }

        internal MatchTag(MatchTagType type, string value)
        {
            Type = type;
            Value = value;
        }
    }

    internal sealed class MatchTemplate
    {
        private static readonly Regex TagRegex = new Regex(@"\{(?<type>EXE|CTL):(?<value>.*?)\}", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        private readonly ExpressionNode _expression;

        internal string TitlePattern { get; private set; }

        private MatchTemplate(string titlePattern, ExpressionNode expression)
        {
            TitlePattern = titlePattern;
            _expression = expression;
        }

        internal bool Matches(Func<MatchTag, bool> matchTag)
        {
            if (matchTag == null) throw new ArgumentNullException("matchTag");
            return _expression.Evaluate(matchTag);
        }

        internal bool MatchesTitle(string title, Func<string, string, bool> matchTitle)
        {
            if (matchTitle == null) throw new ArgumentNullException("matchTitle");
            if (string.IsNullOrWhiteSpace(TitlePattern)) return true;
            return matchTitle(title ?? string.Empty, TitlePattern);
        }

        internal static bool TryParse(string template, out MatchTemplate parsed, out bool containsTags)
        {
            parsed = null;
            containsTags = false;
            if (template == null) return false;

            Match firstTag = TagRegex.Match(template);
            if (!firstTag.Success) return false;
            containsTags = true;

            string titlePattern = template.Substring(0, firstTag.Index);
            string expressionText = template.Substring(firstTag.Index);
            List<Token> tokens;
            if (!TryTokenize(expressionText, out tokens)) return false;

            var parser = new ExpressionParser(tokens);
            ExpressionNode expression = parser.Parse();
            if (expression == null || parser.Position != tokens.Count) return false;

            parsed = new MatchTemplate(titlePattern, expression);
            return true;
        }

        private static bool TryTokenize(string text, out List<Token> tokens)
        {
            tokens = new List<Token>();
            int index = 0;
            while (index < text.Length)
            {
                if (char.IsWhiteSpace(text[index]))
                {
                    index++;
                    continue;
                }

                Match tagMatch = TagRegex.Match(text, index);
                if (tagMatch.Success && tagMatch.Index == index)
                {
                    MatchTagType type = string.Equals(tagMatch.Groups["type"].Value, "EXE", StringComparison.OrdinalIgnoreCase)
                        ? MatchTagType.Exe
                        : MatchTagType.Ctl;
                    tokens.Add(new Token(TokenType.Tag, new MatchTag(type, tagMatch.Groups["value"].Value)));
                    index += tagMatch.Length;
                    continue;
                }

                if (text[index] == '(')
                {
                    tokens.Add(new Token(TokenType.LeftParenthesis, null));
                    index++;
                    continue;
                }
                if (text[index] == ')')
                {
                    tokens.Add(new Token(TokenType.RightParenthesis, null));
                    index++;
                    continue;
                }

                if (StartsWithOperator(text, index, "AND"))
                {
                    tokens.Add(new Token(TokenType.And, null));
                    index += 3;
                    continue;
                }
                if (StartsWithOperator(text, index, "OR"))
                {
                    tokens.Add(new Token(TokenType.Or, null));
                    index += 2;
                    continue;
                }

                return false;
            }

            return tokens.Count > 0;
        }

        private static bool StartsWithOperator(string text, int index, string op)
        {
            if (index + op.Length > text.Length || string.Compare(text, index, op, 0, op.Length, StringComparison.OrdinalIgnoreCase) != 0)
                return false;

            int afterOperator = index + op.Length;
            if (afterOperator == text.Length) return true;

            char next = text[afterOperator];
            return !char.IsLetterOrDigit(next) && next != '_';
        }

        private enum TokenType
        {
            Tag,
            And,
            Or,
            LeftParenthesis,
            RightParenthesis
        }

        private sealed class Token
        {
            internal TokenType Type { get; private set; }
            internal MatchTag Tag { get; private set; }

            internal Token(TokenType type, MatchTag tag)
            {
                Type = type;
                Tag = tag;
            }
        }

        private abstract class ExpressionNode
        {
            internal abstract bool Evaluate(Func<MatchTag, bool> matchTag);
        }

        private sealed class TagNode : ExpressionNode
        {
            private readonly MatchTag _tag;

            internal TagNode(MatchTag tag)
            {
                _tag = tag;
            }

            internal override bool Evaluate(Func<MatchTag, bool> matchTag)
            {
                return matchTag(_tag);
            }
        }

        private sealed class AndNode : ExpressionNode
        {
            private readonly ExpressionNode _left;
            private readonly ExpressionNode _right;

            internal AndNode(ExpressionNode left, ExpressionNode right)
            {
                _left = left;
                _right = right;
            }

            internal override bool Evaluate(Func<MatchTag, bool> matchTag)
            {
                return _left.Evaluate(matchTag) && _right.Evaluate(matchTag);
            }
        }

        private sealed class OrNode : ExpressionNode
        {
            private readonly ExpressionNode _left;
            private readonly ExpressionNode _right;

            internal OrNode(ExpressionNode left, ExpressionNode right)
            {
                _left = left;
                _right = right;
            }

            internal override bool Evaluate(Func<MatchTag, bool> matchTag)
            {
                return _left.Evaluate(matchTag) || _right.Evaluate(matchTag);
            }
        }

        private sealed class ExpressionParser
        {
            private readonly List<Token> _tokens;
            internal int Position { get; private set; }

            internal ExpressionParser(List<Token> tokens)
            {
                _tokens = tokens;
            }

            internal ExpressionNode Parse()
            {
                if (_tokens.Count == 0) return null;
                return ParseOr();
            }

            private ExpressionNode ParseOr()
            {
                ExpressionNode expression = ParseAnd();
                while (expression != null && IsNext(TokenType.Or))
                {
                    Position++;
                    ExpressionNode right = ParseAnd();
                    if (right == null) return null;
                    expression = new OrNode(expression, right);
                }
                return expression;
            }

            private ExpressionNode ParseAnd()
            {
                ExpressionNode expression = ParsePrimary();
                while (expression != null)
                {
                    if (IsNext(TokenType.And))
                    {
                        Position++;
                        ExpressionNode right = ParsePrimary();
                        if (right == null) return null;
                        expression = new AndNode(expression, right);
                    }
                    else if (IsNext(TokenType.Tag) || IsNext(TokenType.LeftParenthesis))
                    {
                        ExpressionNode right = ParsePrimary();
                        if (right == null) return null;
                        expression = new AndNode(expression, right);
                    }
                    else
                    {
                        break;
                    }
                }
                return expression;
            }

            private ExpressionNode ParsePrimary()
            {
                if (Position >= _tokens.Count) return null;

                Token token = _tokens[Position];
                if (token.Type == TokenType.Tag)
                {
                    Position++;
                    return new TagNode(token.Tag);
                }

                if (token.Type != TokenType.LeftParenthesis) return null;
                Position++;
                ExpressionNode expression = ParseOr();
                if (expression == null || !IsNext(TokenType.RightParenthesis)) return null;
                Position++;
                return expression;
            }

            private bool IsNext(TokenType type)
            {
                return Position < _tokens.Count && _tokens[Position].Type == type;
            }
        }
    }
}
