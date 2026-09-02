using System;
using System.Collections.Generic;
using System.Globalization;

namespace AtmosphereKernel.Core.Expression
{
    /// <summary>
    /// 表达式求值器（交互方案 trigger/effect 表达式专用）：
    /// 支持数值（含小数）、维度名变量、+ - * / 四则运算、括号、一元负号；
    /// * / 优先级高于 + -，括号改变优先级。
    /// 语法错误抛 FormatException（中文信息），由调用方转换为结果返回，不吞异常。
    /// </summary>
    public static class ExpressionEvaluator
    {
        private enum TokenType { Number, Ident, Plus, Minus, Star, Slash, LParen, RParen, End }

        private struct Token
        {
            public TokenType Type;
            public string Text;
        }

        /// <summary>求值表达式：expr 中的维度名从 variables 取当前值；未知维度名/语法错误抛 FormatException。</summary>
        public static double Evaluate(string expr, IDictionary<string, double> variables)
        {
            if (string.IsNullOrWhiteSpace(expr)) { throw new FormatException("表达式不能为空"); }
            if (variables == null) { throw new FormatException("变量表不能为空"); }
            var tokens = Tokenize(expr);
            int pos = 0;
            double value = ParseExpr(tokens, ref pos, variables);
            if (tokens[pos].Type != TokenType.End)
            {
                throw new FormatException("表达式含多余内容: " + tokens[pos].Text);
            }
            return value;
        }

        /// <summary>
        /// 语法校验（配置加载/注册时用）：与 Evaluate 相同的语法规则但不执行数值运算（避免除零误报），
        /// 表达式中的维度名必须位于 knownNames；非法抛 FormatException。
        /// </summary>
        public static void Validate(string expr, ISet<string> knownNames)
        {
            if (string.IsNullOrWhiteSpace(expr)) { throw new FormatException("表达式不能为空"); }
            if (knownNames == null) { throw new FormatException("维度名集合不能为空"); }
            var tokens = Tokenize(expr);
            int pos = 0;
            CheckExpr(tokens, ref pos, knownNames);
            if (tokens[pos].Type != TokenType.End)
            {
                throw new FormatException("表达式含多余内容: " + tokens[pos].Text);
            }
        }

        // ==================== token 化 ====================

        private static List<Token> Tokenize(string expr)
        {
            var list = new List<Token>();
            int i = 0;
            while (i < expr.Length)
            {
                char c = expr[i];
                if (char.IsWhiteSpace(c)) { i++; continue; }
                if (char.IsDigit(c))
                {
                    int start = i;
                    while (i < expr.Length && (char.IsDigit(expr[i]) || expr[i] == '.')) { i++; }
                    list.Add(new Token { Type = TokenType.Number, Text = expr.Substring(start, i - start) });
                    continue;
                }
                if (char.IsLetter(c) || c == '_')
                {
                    int start = i;
                    while (i < expr.Length && (char.IsLetterOrDigit(expr[i]) || expr[i] == '_')) { i++; }
                    list.Add(new Token { Type = TokenType.Ident, Text = expr.Substring(start, i - start) });
                    continue;
                }
                switch (c)
                {
                    case '+': list.Add(new Token { Type = TokenType.Plus, Text = "+" }); break;
                    case '-': list.Add(new Token { Type = TokenType.Minus, Text = "-" }); break;
                    case '*': list.Add(new Token { Type = TokenType.Star, Text = "*" }); break;
                    case '/': list.Add(new Token { Type = TokenType.Slash, Text = "/" }); break;
                    case '(': list.Add(new Token { Type = TokenType.LParen, Text = "(" }); break;
                    case ')': list.Add(new Token { Type = TokenType.RParen, Text = ")" }); break;
                    default: throw new FormatException("非法字符: '" + c + "'");
                }
                i++;
            }
            list.Add(new Token { Type = TokenType.End });
            return list;
        }

        // ==================== 语法校验（配置加载用，不执行运算） ====================

        private static void CheckExpr(List<Token> tokens, ref int pos, ISet<string> knownNames)
        {
            CheckTerm(tokens, ref pos, knownNames);
            while (tokens[pos].Type == TokenType.Plus || tokens[pos].Type == TokenType.Minus)
            {
                pos++;
                CheckTerm(tokens, ref pos, knownNames);
            }
        }

        private static void CheckTerm(List<Token> tokens, ref int pos, ISet<string> knownNames)
        {
            CheckFactor(tokens, ref pos, knownNames);
            while (tokens[pos].Type == TokenType.Star || tokens[pos].Type == TokenType.Slash)
            {
                pos++;
                CheckFactor(tokens, ref pos, knownNames);
            }
        }

        private static void CheckFactor(List<Token> tokens, ref int pos, ISet<string> knownNames)
        {
            Token t = tokens[pos];
            switch (t.Type)
            {
                case TokenType.Number:
                    double n;
                    if (!double.TryParse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out n))
                    {
                        throw new FormatException("无效数值: " + t.Text);
                    }
                    pos++;
                    return;

                case TokenType.Ident:
                    if (!knownNames.Contains(t.Text)) { throw new FormatException("未知维度名: " + t.Text); }
                    pos++;
                    return;

                case TokenType.Minus:
                    pos++;
                    CheckFactor(tokens, ref pos, knownNames);
                    return;

                case TokenType.LParen:
                    pos++;
                    CheckExpr(tokens, ref pos, knownNames);
                    if (tokens[pos].Type != TokenType.RParen)
                    {
                        throw new FormatException("缺少右括号");
                    }
                    pos++;
                    return;

                default:
                    throw new FormatException("意外的符号: " + (t.Type == TokenType.End ? "表达式结尾" : t.Text));
            }
        }

        // ==================== 递归下降解析：Expr → Term → Factor ====================

        private static double ParseExpr(List<Token> tokens, ref int pos, IDictionary<string, double> variables)
        {
            double left = ParseTerm(tokens, ref pos, variables);
            while (true)
            {
                TokenType tt = tokens[pos].Type;
                if (tt == TokenType.Plus || tt == TokenType.Minus)
                {
                    pos++;
                    double right = ParseTerm(tokens, ref pos, variables);
                    left = tt == TokenType.Plus ? left + right : left - right;
                }
                else { break; }
            }
            return left;
        }

        private static double ParseTerm(List<Token> tokens, ref int pos, IDictionary<string, double> variables)
        {
            double left = ParseFactor(tokens, ref pos, variables);
            while (true)
            {
                TokenType tt = tokens[pos].Type;
                if (tt == TokenType.Star || tt == TokenType.Slash)
                {
                    pos++;
                    double right = ParseFactor(tokens, ref pos, variables);
                    if (tt == TokenType.Star)
                    {
                        left *= right;
                    }
                    else
                    {
                        if (right == 0.0) { throw new FormatException("除零错误"); }
                        left /= right;
                    }
                }
                else { break; }
            }
            return left;
        }

        private static double ParseFactor(List<Token> tokens, ref int pos, IDictionary<string, double> variables)
        {
            Token t = tokens[pos];
            switch (t.Type)
            {
                case TokenType.Number:
                    double n;
                    if (!double.TryParse(t.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out n))
                    {
                        throw new FormatException("无效数值: " + t.Text);
                    }
                    pos++;
                    return n;

                case TokenType.Ident:
                    double v;
                    if (!variables.TryGetValue(t.Text, out v))
                    {
                        throw new FormatException("未知维度名: " + t.Text);
                    }
                    pos++;
                    return v;

                case TokenType.Minus:
                    pos++;
                    return -ParseFactor(tokens, ref pos, variables);

                case TokenType.LParen:
                    pos++;
                    double inner = ParseExpr(tokens, ref pos, variables);
                    if (tokens[pos].Type != TokenType.RParen)
                    {
                        throw new FormatException("缺少右括号");
                    }
                    pos++;
                    return inner;

                default:
                    throw new FormatException("意外的符号: " + (t.Type == TokenType.End ? "表达式结尾" : t.Text));
            }
        }
    }
}
