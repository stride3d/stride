// Copyright (c) .NET Foundation and Contributors (https://dotnetfoundation.org/ & https://stride3d.net)
// Distributed under the MIT license. See the LICENSE.md file in the project root for more information.

using Stride.Shaders.Core;

namespace Stride.Shaders.Parsing.Parlot;

/// <summary>
/// Produces Stride-compatible parse diagnostics when the source-generated Parlot parser rejects invalid SDSL/SDFX input.
/// Invoked only on the failure path so valid shaders incur zero overhead.
/// </summary>
internal static class ParlotSDSLErrorReporter
{
    private enum TokenKind : byte
    {
        Word,
        Number,
        String,
        Punct,
    }

    private readonly record struct Token(int Start, int End, TokenKind Kind)
    {
        public ReadOnlySpan<char> Span(string code) => code.AsSpan(Start, End - Start);
        public bool Is(string code, string text) => code.AsSpan(Start, End - Start).Equals(text, StringComparison.Ordinal);
        public bool IsChar(string code, char c) => End - Start == 1 && code[Start] == c;
    }

    private enum ScopeKind : byte
    {
        Root,
        Namespace,
        Shader,
        Effect,
        Params,
        CBuffer,
        TBuffer,
        RGroup,
        Struct,
        Switch,
        Block,
        Initializer,
    }

    private struct ScopeFrame
    {
        public ScopeKind Kind;
        public string Label;
        public string Name;
        public ScopeKind LastDeclKind;
        public string? LastDeclName;
        public int ParenDepth;
    }

    internal static ParseResult CreateErrorResult(string code, bool isEffectFile, int failureOffset)
    {
        var result = new ParseResult();
        var clamped = Math.Clamp(failureOffset, 0, code.Length);
        var tokenPos = ParlotSDSLHelpers.SkipLeadingTrivia(code, clamped, code.Length);
        var tokens = Tokenize(code);

        // Build scope state up to tokenPos AND full brace balance to EOF.
        var scopesAtError = new List<ScopeFrame>(8)
        {
            new() { Kind = ScopeKind.Root, Label = "", Name = "" }
        };
        var stmtStartIdx = 0;
        var errorTokenIdx = tokens.Count;
        var trackedUpToError = false;

        // Track full-file brace stack for unclosed-brace detection at EOF.
        var fullScopes = new List<ScopeFrame>(8)
        {
            new() { Kind = ScopeKind.Root, Label = "", Name = "" }
        };

        var scopeStmtStart = new List<int>(8) { 0 };
        var fullScopeStmtStart = new List<int>(8) { 0 };

        for (var i = 0; i < tokens.Count; i++)
        {
            var tok = tokens[i];
            if (!trackedUpToError && tok.Start >= tokenPos)
            {
                errorTokenIdx = i;
                stmtStartIdx = scopeStmtStart[^1];
                trackedUpToError = true;
            }

            if (tok.IsChar(code, '('))
            {
                var frame = fullScopes[^1];
                frame.ParenDepth++;
                fullScopes[^1] = frame;
                if (!trackedUpToError)
                {
                    var errFrame = scopesAtError[^1];
                    errFrame.ParenDepth++;
                    scopesAtError[^1] = errFrame;
                }
            }
            else if (tok.IsChar(code, ')'))
            {
                if (fullScopes[^1].ParenDepth > 0)
                {
                    var frame = fullScopes[^1];
                    frame.ParenDepth--;
                    fullScopes[^1] = frame;
                }
                if (!trackedUpToError && scopesAtError[^1].ParenDepth > 0)
                {
                    var errFrame = scopesAtError[^1];
                    errFrame.ParenDepth--;
                    scopesAtError[^1] = errFrame;
                }
            }
            else if (tok.IsChar(code, '{'))
            {
                var frame = ClassifyOpenBrace(code, tokens, i, fullScopes[^1].Kind, fullScopeStmtStart[^1]);
                fullScopes.Add(frame);
                fullScopeStmtStart.Add(i + 1);
                if (!trackedUpToError)
                {
                    scopesAtError.Add(frame);
                    scopeStmtStart.Add(i + 1);
                }
            }
            else if (tok.IsChar(code, '}'))
            {
                if (fullScopes.Count > 1)
                {
                    var closed = fullScopes[^1];
                    fullScopes.RemoveAt(fullScopes.Count - 1);
                    fullScopeStmtStart.RemoveAt(fullScopeStmtStart.Count - 1);
                    RecordCompletedDecl(fullScopes, closed);
                    if (closed.Kind != ScopeKind.Initializer)
                        fullScopeStmtStart[^1] = i + 1;
                }
                if (!trackedUpToError && scopesAtError.Count > 1)
                {
                    var closed = scopesAtError[^1];
                    scopesAtError.RemoveAt(scopesAtError.Count - 1);
                    scopeStmtStart.RemoveAt(scopeStmtStart.Count - 1);
                    RecordCompletedDecl(scopesAtError, closed);
                    if (closed.Kind != ScopeKind.Initializer)
                        scopeStmtStart[^1] = i + 1;
                }
            }
            else if (tok.IsChar(code, ';'))
            {
                // Keep statement start at `for` while its header parenthesis is still open.
                if (fullScopes[^1].ParenDepth == 0)
                    fullScopeStmtStart[^1] = i + 1;
                if (!trackedUpToError && scopesAtError[^1].ParenDepth == 0)
                    scopeStmtStart[^1] = i + 1;
            }
            else if (tok.IsChar(code, ':'))
            {
                // `case X:` or `default:` inside a switch starts a new statement after `:`
                var topKind = fullScopes[^1].Kind;
                if (topKind == ScopeKind.Switch && fullScopes[^1].ParenDepth == 0 && IsSwitchLabelColon(code, tokens, fullScopeStmtStart[^1], i))
                {
                    fullScopeStmtStart[^1] = i + 1;
                    if (!trackedUpToError)
                        scopeStmtStart[^1] = i + 1;
                }
            }
        }

        if (!trackedUpToError)
        {
            errorTokenIdx = tokens.Count;
            stmtStartIdx = scopeStmtStart[^1];
        }

        var error = DiagnoseError(code, isEffectFile, tokenPos, tokens, errorTokenIdx, stmtStartIdx, scopesAtError, fullScopes);
        result.Errors.Add(error);
        return result;
    }

    internal static ParseError? DiagnoseNumberError(string text)
    {
        var pos = ParlotSDSLHelpers.SkipLeadingTrivia(text, 0, text.Length);
        if (TryDiagnoseNumberAt(text, pos, out var message, out var errPos))
            return CreateError(text, errPos, message);
        return CreateError(text, pos, SDSLErrorMessages.SDSL0001);
    }

    private static ParseError DiagnoseError(
        string code,
        bool isEffectFile,
        int tokenPos,
        List<Token> tokens,
        int errorTokenIdx,
        int stmtStartIdx,
        List<ScopeFrame> scopesAtError,
        List<ScopeFrame> fullScopes)
    {
        var currentScope = scopesAtError[^1];

        // 1. Unclosed brace at end of file (SDSL0051)
        if (tokenPos == code.Length && fullScopes.Count > 1)
        {
            var innermost = fullScopes[^1];
            return CreateError(code, code.Length, string.Format(SDSLErrorMessages.SDSL0051, innermost.Label));
        }

        // Clamp stmtStartIdx to a valid token inside the current statement/element.
        var stmtEndIdx = FindStatementEnd(code, tokens, stmtStartIdx);

        // 2. Unsupported typedef forms (SDSL0324) and reserved typedef alias (SDSL0048)
        if (TryDiagnoseTypeDef(code, tokens, stmtStartIdx, stmtEndIdx, errorTokenIdx, currentScope.Kind, out var typeDefError))
            return typeDefError;

        // 3. Composition or stream declared inside cbuffer / tbuffer / rgroup (SDSL0050)
        if (currentScope.Kind is ScopeKind.CBuffer or ScopeKind.TBuffer or ScopeKind.RGroup
            && TryDiagnoseBufferMember(code, tokens, stmtStartIdx, stmtEndIdx, currentScope, out var bufferError))
            return bufferError;

        // 4. 1-row or 1-column matrix constructor: float3x1(...), int1x2(...) (SDSL0155)
        if (TryDiagnoseOneRowOrColumnMatrixConstructor(code, tokens, stmtStartIdx, stmtEndIdx, out var matrixError))
            return matrixError;

        // 4b. Vector / matrix / scalar constructor with too many arguments: float2(1, 2, 3) (SDSL0005)
        if (TryDiagnoseTooManyNumericConstructorValues(code, tokens, stmtStartIdx, stmtEndIdx, out var tooManyError))
            return tooManyError;

        // 5. Malformed integer literal (unsupported 8/16-bit suffix, invalid suffix, overflow)
        if (TryDiagnoseNumberNearError(code, tokens, errorTokenIdx, tokenPos, out var numberError))
            return numberError;

        // 6. Reserved word used as a variable / member / struct-field name (SDSL0048)
        if (TryDiagnoseReservedWordAsName(code, tokens, stmtStartIdx, stmtEndIdx, currentScope.Kind, out var reservedError))
            return reservedError;

        // 6b. Non-abstract method declaration ending with ';' instead of a body (SDSL0040)
        if (currentScope.Kind == ScopeKind.Shader
            && TryDiagnoseMissingMethodBody(code, tokens, stmtStartIdx, stmtEndIdx, out var missingBodyError))
            return missingBodyError;

        // 7. Code after the end of a shader (SDSL0049)
        if (currentScope.Kind is ScopeKind.Root or ScopeKind.Namespace
            && currentScope.LastDeclKind == ScopeKind.Shader
            && currentScope.LastDeclName is not null
            && errorTokenIdx < tokens.Count
            && !StartsTopLevelDeclaration(code, tokens, errorTokenIdx, isEffectFile))
        {
            return CreateError(code, tokenPos, string.Format(SDSLErrorMessages.SDSL0049, currentScope.LastDeclName));
        }

        // 7b. Missing closing parenthesis: F(a;, if (a { }, (a + b; (SDSL0018)
        if (TryDiagnoseMissingClosingParenthesis(code, tokens, stmtStartIdx, errorTokenIdx, tokenPos, out var missingParenError))
            return missingParenError;

        // 8. Return statement with invalid expression or missing semicolon (SDSL0041)
        if (currentScope.Kind is ScopeKind.Block or ScopeKind.Switch
            && stmtStartIdx < tokens.Count
            && tokens[stmtStartIdx].Is(code, "return"))
        {
            return CreateError(code, tokenPos, SDSLErrorMessages.SDSL0041);
        }

        // 8b. Missing semicolon at end of a statement or local declaration: int b = 1 } (SDSL0033)
        if (currentScope.Kind is ScopeKind.Block or ScopeKind.Switch
            && TryDiagnoseMissingSemicolon(code, tokens, stmtStartIdx, errorTokenIdx, tokenPos, out var missingSemiError))
            return missingSemiError;

        // 9. General parse error at exact bad token
        return CreateError(code, tokenPos, SDSLErrorMessages.SDSL0001);
    }

    private static bool TryDiagnoseTooManyNumericConstructorValues(
        string code,
        List<Token> tokens,
        int stmtStartIdx,
        int stmtEndIdx,
        out ParseError error)
    {
        error = default;
        for (var i = stmtStartIdx; i + 1 < stmtEndIdx; i++)
        {
            if (tokens[i].Kind != TokenKind.Word || !tokens[i + 1].IsChar(code, '('))
                continue;

            var word = tokens[i].Span(code).ToString();
            if (!SymbolType.TryGetNumeric(word, out var numericType))
                continue;

            var maxValues = numericType switch
            {
                ScalarType => 1,
                VectorType v => v.Size,
                MatrixType m => m.Rows * m.Columns,
                _ => int.MaxValue,
            };

            // Walk top-level arguments inside the matching `(...)`.
            var openParen = i + 1;
            var depth = 0;
            var argCount = 0;
            var firstExcessPos = -1;
            var closed = false;
            var expectArg = true;

            for (var j = openParen + 1; j < stmtEndIdx; j++)
            {
                var tok = tokens[j];
                if (tok.IsChar(code, '(') || tok.IsChar(code, '[') || tok.IsChar(code, '{'))
                {
                    if (depth == 0 && expectArg)
                    {
                        argCount++;
                        if (argCount == maxValues + 1)
                            firstExcessPos = tok.Start;
                        expectArg = false;
                    }
                    depth++;
                }
                else if (tok.IsChar(code, ')'))
                {
                    if (depth == 0)
                    {
                        closed = true;
                        break;
                    }
                    depth--;
                }
                else if (tok.IsChar(code, ']') || tok.IsChar(code, '}'))
                {
                    depth--;
                }
                else if (depth == 0 && tok.IsChar(code, ','))
                {
                    expectArg = true;
                }
                else if (depth == 0 && expectArg)
                {
                    argCount++;
                    if (argCount == maxValues + 1)
                        firstExcessPos = tok.Start;
                    expectArg = false;
                }
            }

            if (closed && argCount > maxValues && firstExcessPos >= 0)
            {
                error = CreateError(code, firstExcessPos, SDSLErrorMessages.SDSL0005, isAboutToken: true);
                return true;
            }
        }
        return false;
    }

    private static bool TryDiagnoseMissingMethodBody(
        string code,
        List<Token> tokens,
        int stmtStartIdx,
        int stmtEndIdx,
        out ParseError error)
    {
        error = default;
        if (stmtStartIdx >= stmtEndIdx)
            return false;

        var idx = stmtStartIdx;

        // Skip optional attribute lists: `[...]`
        while (idx < stmtEndIdx && tokens[idx].IsChar(code, '['))
            idx = SkipBalanced(code, tokens, idx, stmtEndIdx, '[', ']');

        var hasAbstract = false;
        while (idx < stmtEndIdx && tokens[idx].Kind == TokenKind.Word && IsMemberModifier(tokens[idx].Span(code)))
        {
            if (tokens[idx].Is(code, "abstract"))
                hasAbstract = true;
            idx++;
        }

        if (hasAbstract || idx >= stmtEndIdx || tokens[idx].Kind != TokenKind.Word)
            return false;

        if (IsNonTypeMemberKeyword(tokens[idx].Span(code)))
            return false;

        // Return type
        var afterType = SkipTypeName(code, tokens, idx, stmtEndIdx);
        if (afterType == idx || afterType >= stmtEndIdx)
            return false;

        // Method name, optionally qualified (`Base.Name` or `Base<T>.Name`)
        idx = afterType;
        if (tokens[idx].Kind != TokenKind.Word || ParlotSDSLHelpers.IsKeyword(tokens[idx].Span(code)))
            return false;
        idx++;
        if (idx < stmtEndIdx && tokens[idx].IsChar(code, '<'))
            idx = SkipBalanced(code, tokens, idx, stmtEndIdx, '<', '>');
        if (idx < stmtEndIdx && tokens[idx].IsChar(code, '.'))
        {
            idx++;
            if (idx >= stmtEndIdx || tokens[idx].Kind != TokenKind.Word || ParlotSDSLHelpers.IsKeyword(tokens[idx].Span(code)))
                return false;
            idx++;
        }

        // Parameter list `(...)`
        if (idx >= stmtEndIdx || !tokens[idx].IsChar(code, '('))
            return false;
        var afterParams = SkipBalanced(code, tokens, idx, stmtEndIdx, '(', ')');
        if (afterParams <= idx || afterParams >= stmtEndIdx)
            return false;
        idx = afterParams;

        // Optional return semantic `: SEMANTIC`
        if (idx < stmtEndIdx && tokens[idx].IsChar(code, ':'))
        {
            idx++;
            if (idx >= stmtEndIdx || tokens[idx].Kind != TokenKind.Word)
                return false;
            idx++;
        }

        // Non-abstract method ended with `;` instead of `{ ... }`
        if (idx < stmtEndIdx && tokens[idx].IsChar(code, ';'))
        {
            error = CreateError(code, tokens[idx].Start, SDSLErrorMessages.SDSL0040, isAboutToken: true);
            return true;
        }

        return false;
    }

    private static bool TryDiagnoseMissingClosingParenthesis(
        string code,
        List<Token> tokens,
        int stmtStartIdx,
        int errorTokenIdx,
        int tokenPos,
        out ParseError error)
    {
        error = default;
        if (stmtStartIdx >= errorTokenIdx || errorTokenIdx > tokens.Count)
            return false;

        var openParens = 0;
        var inForHeader = tokens[stmtStartIdx].Is(code, "for");
        var forSemicolons = 0;

        for (var i = stmtStartIdx; i < errorTokenIdx; i++)
        {
            if (tokens[i].IsChar(code, '('))
                openParens++;
            else if (tokens[i].IsChar(code, ')'))
            {
                if (openParens > 0)
                    openParens--;
            }
            else if (inForHeader && openParens == 1 && tokens[i].IsChar(code, ';'))
            {
                forSemicolons++;
            }
        }

        if (openParens <= 0)
            return false;

        // Only report missing `)` when the bad token is a delimiter that terminates the enclosing construct
        // (`;`, `{`, `}`, `]`) — not `)` itself (e.g. `F(a + );` is a missing operand, not a missing `)`).
        if (errorTokenIdx < tokens.Count)
        {
            var errTok = tokens[errorTokenIdx];
            var isTerminator = errTok.IsChar(code, ';') || errTok.IsChar(code, '{') || errTok.IsChar(code, '}') || errTok.IsChar(code, ']');
            if (!isTerminator)
                return false;
            if (inForHeader && errTok.IsChar(code, ';') && forSemicolons < 2)
                return false;
        }

        // If the immediately preceding token is an operator/comma/open-delimiter, the missing piece is an operand, not `)`.
        if (!EndsValueOrParameter(code, tokens, errorTokenIdx - 1))
            return false;

        error = CreateError(code, tokenPos, SDSLErrorMessages.SDSL0018);
        return true;
    }

    private static bool TryDiagnoseMissingSemicolon(
        string code,
        List<Token> tokens,
        int stmtStartIdx,
        int errorTokenIdx,
        int tokenPos,
        out ParseError error)
    {
        error = default;
        if (stmtStartIdx >= errorTokenIdx || errorTokenIdx > tokens.Count)
            return false;

        // If the bad token itself is `;`, the semicolon is not what's missing.
        if (errorTokenIdx < tokens.Count && tokens[errorTokenIdx].IsChar(code, ';'))
            return false;

        // Control-flow headers (`if`, `for`, `while`, `switch`, ...) have their own syntax.
        if (tokens[stmtStartIdx].Kind == TokenKind.Word
            && tokens[stmtStartIdx].Span(code) is "if" or "else" or "for" or "foreach" or "while" or "do" or "switch" or "case" or "default")
            return false;

        // Must have balanced `(...)` and `[...]` before the error token.
        var openParens = 0;
        var openBrackets = 0;
        for (var i = stmtStartIdx; i < errorTokenIdx; i++)
        {
            if (tokens[i].IsChar(code, '(')) openParens++;
            else if (tokens[i].IsChar(code, ')')) openParens--;
            else if (tokens[i].IsChar(code, '[')) openBrackets++;
            else if (tokens[i].IsChar(code, ']')) openBrackets--;
        }
        if (openParens != 0 || openBrackets != 0)
            return false;

        if (!EndsValueOrParameter(code, tokens, errorTokenIdx - 1))
            return false;

        error = CreateError(code, tokenPos, SDSLErrorMessages.SDSL0033);
        return true;
    }

    private static bool EndsValueOrParameter(string code, List<Token> tokens, int idx)
    {
        if (idx < 0 || idx >= tokens.Count)
            return false;
        var tok = tokens[idx];
        if (tok.Kind is TokenKind.Word or TokenKind.Number or TokenKind.String)
            return true;
        if (tok.IsChar(code, ')') || tok.IsChar(code, ']') || tok.IsChar(code, '}'))
            return true;
        // Postfix `++` / `--`
        if (idx > 0 && ((tok.IsChar(code, '+') && tokens[idx - 1].IsChar(code, '+'))
            || (tok.IsChar(code, '-') && tokens[idx - 1].IsChar(code, '-'))))
            return true;
        return false;
    }

    private static bool TryDiagnoseTypeDef(
        string code,
        List<Token> tokens,
        int stmtStartIdx,
        int stmtEndIdx,
        int errorTokenIdx,
        ScopeKind scopeKind,
        out ParseError error)
    {
        error = default;
        var tdIdx = -1;
        if (stmtStartIdx < tokens.Count && tokens[stmtStartIdx].Is(code, "typedef"))
            tdIdx = stmtStartIdx;
        else if (errorTokenIdx < tokens.Count && tokens[errorTokenIdx].Is(code, "typedef"))
            tdIdx = errorTokenIdx;

        if (tdIdx < 0 || tdIdx + 1 >= tokens.Count)
            return false;

        // Must be `typedef` followed by whitespace (whole keyword)
        if (tokens[tdIdx + 1].Start == tokens[tdIdx].End)
            return false;

        if (scopeKind is ScopeKind.Root or ScopeKind.Namespace)
        {
            error = CreateError(
                code,
                tokens[tdIdx].Start,
                string.Format(SDSLErrorMessages.SDSL0324, "A typedef outside a shader", "Declare it in the shader that uses it: its name works only in that shader."),
                isAboutToken: true);
            return true;
        }

        if (scopeKind is ScopeKind.Block or ScopeKind.Switch)
        {
            error = CreateError(
                code,
                tokens[tdIdx].Start,
                string.Format(SDSLErrorMessages.SDSL0324, "A typedef in a method", "Declare it in the shader, outside the methods."),
                isAboutToken: true);
            return true;
        }

        if (scopeKind == ScopeKind.Shader)
        {
            var next = tokens[tdIdx + 1];
            var nextSpan = next.Span(code);
            if (next.Kind == TokenKind.Word
                && nextSpan is "const" or "row_major" or "column_major" or "struct")
            {
                var kw = nextSpan.ToString();
                var fix = kw == "struct"
                    ? "Declare the struct on its own (struct Name { ... };), then use its name, or write typedef Name OtherName;."
                    : $"Write {kw} where the type is used.";
                error = CreateError(
                    code,
                    next.Start,
                    string.Format(SDSLErrorMessages.SDSL0324, $"{kw} in a typedef", fix),
                    isAboutToken: true);
                return true;
            }

            // Check for reserved word as typedef alias: `typedef int float;`
            var idx = SkipTypeName(code, tokens, tdIdx + 1, stmtEndIdx);
            if (idx > tdIdx + 1)
            {
                while (idx < stmtEndIdx)
                {
                    if (IsReservedNameShape(code, tokens, idx, out var reservedWord))
                    {
                        error = CreateError(
                            code,
                            tokens[idx].Start,
                            string.Format(SDSLErrorMessages.SDSL0048, reservedWord),
                            isAboutToken: true);
                        return true;
                    }
                    // Advance past `name[...]` and `,`
                    idx++;
                    while (idx < stmtEndIdx && tokens[idx].IsChar(code, '['))
                        idx = SkipBalanced(code, tokens, idx, stmtEndIdx, '[', ']');
                    if (idx < stmtEndIdx && tokens[idx].IsChar(code, ','))
                        idx++;
                    else
                        break;
                }
            }
        }

        return false;
    }

    private static bool TryDiagnoseBufferMember(
        string code,
        List<Token> tokens,
        int stmtStartIdx,
        int stmtEndIdx,
        ScopeFrame scope,
        out ParseError error)
    {
        error = default;
        if (stmtStartIdx >= stmtEndIdx)
            return false;

        var memberStartPos = tokens[stmtStartIdx].Start;
        var idx = stmtStartIdx;

        // Skip optional attribute lists: `[Link("X")]`
        while (idx < stmtEndIdx && tokens[idx].IsChar(code, '['))
            idx = SkipBalanced(code, tokens, idx, stmtEndIdx, '[', ']');

        // Skip optional `stage`
        if (idx < stmtEndIdx && tokens[idx].Is(code, "stage"))
            idx++;

        if (idx >= stmtEndIdx)
            return false;

        var kwSpan = tokens[idx].Span(code);
        if (kwSpan is not ("compose" or "stream"))
            return false;
        var kindLabel = kwSpan.Equals("compose", StringComparison.Ordinal) ? "Composition" : "Stream";
        idx++;

        // TypeName
        var afterType = SkipTypeName(code, tokens, idx, stmtEndIdx);
        if (afterType == idx || afterType >= stmtEndIdx)
            return false;

        // Identifier
        var nameTok = tokens[afterType];
        if (nameTok.Kind != TokenKind.Word || ParlotSDSLHelpers.IsKeyword(nameTok.Span(code)))
            return false;

        var blockKind = scope.Kind switch
        {
            ScopeKind.CBuffer => "cbuffer",
            ScopeKind.TBuffer => "tbuffer",
            _ => "rgroup",
        };
        error = CreateError(
            code,
            memberStartPos,
            string.Format(SDSLErrorMessages.SDSL0050, kindLabel, nameTok.Span(code).ToString(), blockKind, scope.Name),
            isAboutToken: true);
        return true;
    }

    private static bool TryDiagnoseOneRowOrColumnMatrixConstructor(
        string code,
        List<Token> tokens,
        int stmtStartIdx,
        int stmtEndIdx,
        out ParseError error)
    {
        error = default;
        for (var i = stmtStartIdx; i + 1 < stmtEndIdx; i++)
        {
            if (tokens[i].Kind == TokenKind.Word && tokens[i + 1].IsChar(code, '('))
            {
                var word = tokens[i].Span(code).ToString();
                if (SymbolType.IsOneRowOrColumnMatrix(word, out var vectorName))
                {
                    error = CreateError(
                        code,
                        tokens[i].Start,
                        string.Format(SDSLErrorMessages.SDSL0155, word, vectorName),
                        isAboutToken: true);
                    return true;
                }
            }
        }
        return false;
    }

    private static bool TryDiagnoseNumberNearError(
        string code,
        List<Token> tokens,
        int errorTokenIdx,
        int tokenPos,
        out ParseError error)
    {
        error = default;

        // Check token at errorTokenIdx and the immediately preceding token (e.g. failure landed on suffix or mid-number).
        if (errorTokenIdx < tokens.Count && tokens[errorTokenIdx].Kind == TokenKind.Number
            && TryDiagnoseNumberAt(code, tokens[errorTokenIdx].Start, out var msg, out var errPos))
        {
            error = CreateError(code, errPos, msg);
            return true;
        }

        if (errorTokenIdx > 0 && tokens[errorTokenIdx - 1].Kind == TokenKind.Number
            && tokens[errorTokenIdx - 1].End >= tokenPos
            && TryDiagnoseNumberAt(code, tokens[errorTokenIdx - 1].Start, out msg, out errPos))
        {
            error = CreateError(code, errPos, msg);
            return true;
        }

        return false;
    }

    private static bool TryDiagnoseNumberAt(string code, int start, out string message, out int errPos)
    {
        message = "";
        errPos = start;
        if (start >= code.Length)
            return false;

        var len = code.Length;
        // Hexadecimal: 0x... / 0X...
        if (start + 1 < len && code[start] == '0' && code[start + 1] is 'x' or 'X')
        {
            var i = start + 2;
            while (i < len && IsHexDigit(code[i]))
                i++;
            if (i == start + 2)
            {
                message = SDSLErrorMessages.SDSL0001;
                errPos = i;
                return true;
            }

            ulong sum = 0;
            for (var k = start + 2; k < i; k++)
            {
                if ((sum >> 60) != 0)
                {
                    message = "Hex value bigger than ulong.";
                    errPos = k;
                    return true;
                }
                sum = (sum << 4) + (uint)HexValue(code[k]);
            }

            return TryDiagnoseIntegerSuffix(code, i, out message, out errPos);
        }

        // Decimal or octal integer (must not be a valid float literal with `.` or exponent)
        if (!char.IsAsciiDigit(code[start]))
            return false;

        var j = start;
        while (j < len && char.IsAsciiDigit(code[j]))
            j++;

        // If followed by `.`, `e`/`E`, or valid float suffix, it's a float literal, not an integer literal.
        if (j < len && (code[j] == '.' || code[j] is 'e' or 'E'))
            return false;
        if (j < len && IsValidFloatSuffix(code, j))
            return false;

        var digits = code.AsSpan(start, j - start);
        var octal = digits.Length > 1 && digits[0] == '0';
        ulong value = 0;
        for (var k = 0; k < digits.Length; k++)
        {
            var digit = (uint)(digits[k] - '0');
            if (octal && digit > 7)
            {
                message = SDSLErrorMessages.SDSL0001;
                errPos = start + k;
                return true;
            }
            var radix = octal ? 8UL : 10UL;
            if (value > (ulong.MaxValue - digit) / radix)
            {
                message = "Integer literal is too large to be represented in any integer type.";
                errPos = start;
                return true;
            }
            value = value * radix + digit;
        }

        return TryDiagnoseIntegerSuffix(code, j, out message, out errPos);
    }

    private static bool TryDiagnoseIntegerSuffix(string code, int suffixStart, out string message, out int errPos)
    {
        message = "";
        errPos = suffixStart;
        var i = suffixStart;
        while (i < code.Length && (char.IsLetterOrDigit(code[i]) || code[i] == '_'))
            i++;
        if (i == suffixStart)
            return false;

        var suffix = code.AsSpan(suffixStart, i - suffixStart);
        if (IsValidIntegerSuffix(suffix))
            return false;

        message = suffix is "u8" or "u16" or "i8" or "i16"
            ? $"8-bit and 16-bit integer literals ('{suffix}' suffix) are not supported."
            : $"Invalid suffix '{suffix}' on integer literal.";
        errPos = suffixStart;
        return true;
    }

    private static bool IsValidIntegerSuffix(ReadOnlySpan<char> suffix) => suffix is
        "u" or "U" or "l" or "L" or "i32" or "u32" or "i64" or "u64" or
        "ul" or "uL" or "Ul" or "UL" or "lu" or "lU" or "Lu" or "LU" or
        "ll" or "LL" or
        "ull" or "uLL" or "Ull" or "ULL" or "llu" or "llU" or "LLu" or "LLU";

    private static bool IsValidFloatSuffix(string code, int pos)
    {
        var i = pos;
        while (i < code.Length && (char.IsLetterOrDigit(code[i]) || code[i] == '_'))
            i++;
        return code.AsSpan(pos, i - pos) is "f" or "h" or "d" or "f16" or "f32" or "f64";
    }

    private static bool TryDiagnoseReservedWordAsName(
        string code,
        List<Token> tokens,
        int stmtStartIdx,
        int stmtEndIdx,
        ScopeKind scopeKind,
        out ParseError error)
    {
        error = default;
        if (stmtStartIdx >= stmtEndIdx)
            return false;

        var idx = stmtStartIdx;

        if (scopeKind is ScopeKind.Block or ScopeKind.Switch)
        {
            // Local variable declaration: `[const | static const] TypeName name [, name2]...`
            if (tokens[idx].Is(code, "static") && idx + 1 < stmtEndIdx && tokens[idx + 1].Is(code, "const"))
                idx += 2;
            else if (tokens[idx].Is(code, "const"))
                idx++;

            if (idx >= stmtEndIdx || tokens[idx].Kind != TokenKind.Word)
                return false;

            if (IsNonTypeStatementKeyword(tokens[idx].Span(code)))
                return false;

            var afterType = SkipTypeName(code, tokens, idx, stmtEndIdx);
            if (afterType == idx || afterType >= stmtEndIdx)
                return false;

            // Check first declarator name (`int triangle = ...;`, `float4 texture = 0;`)
            if (IsReservedNameShape(code, tokens, afterType, out var reservedWord))
            {
                error = CreateError(code, tokens[afterType].Start, string.Format(SDSLErrorMessages.SDSL0048, reservedWord), isAboutToken: true);
                return true;
            }

            // Check subsequent declarators after `,` at nesting depth 0 (`int a, line[2];`)
            var depth = 0;
            for (var i = afterType; i + 1 < stmtEndIdx; i++)
            {
                if (tokens[i].IsChar(code, '(') || tokens[i].IsChar(code, '[') || tokens[i].IsChar(code, '{'))
                    depth++;
                else if (tokens[i].IsChar(code, ')') || tokens[i].IsChar(code, ']') || tokens[i].IsChar(code, '}'))
                    depth--;
                else if (depth == 0 && tokens[i].IsChar(code, ','))
                {
                    if (IsReservedNameShape(code, tokens, i + 1, out reservedWord))
                    {
                        error = CreateError(code, tokens[i + 1].Start, string.Format(SDSLErrorMessages.SDSL0048, reservedWord), isAboutToken: true);
                        return true;
                    }
                }
            }

            return false;
        }

        if (scopeKind is ScopeKind.Shader or ScopeKind.Struct)
        {
            // Member declaration: `[attrs] [modifiers] TypeName name (=|;|,|[)`
            while (idx < stmtEndIdx && tokens[idx].IsChar(code, '['))
                idx = SkipBalanced(code, tokens, idx, stmtEndIdx, '[', ']');

            while (idx < stmtEndIdx && tokens[idx].Kind == TokenKind.Word && IsMemberModifier(tokens[idx].Span(code)))
                idx++;

            if (idx >= stmtEndIdx || tokens[idx].Kind != TokenKind.Word)
                return false;

            if (IsNonTypeMemberKeyword(tokens[idx].Span(code)))
                return false;

            var afterType = SkipTypeName(code, tokens, idx, stmtEndIdx);
            if (afterType == idx || afterType >= stmtEndIdx)
                return false;

            if (IsReservedNameShape(code, tokens, afterType, out var reservedWord))
            {
                error = CreateError(code, tokens[afterType].Start, string.Format(SDSLErrorMessages.SDSL0048, reservedWord), isAboutToken: true);
                return true;
            }
        }

        return false;
    }

    private static bool IsReservedNameShape(string code, List<Token> tokens, int idx, out string word)
    {
        word = "";
        if (idx >= tokens.Count || tokens[idx].Kind != TokenKind.Word)
            return false;

        var span = tokens[idx].Span(code);
        if (!ParlotSDSLHelpers.IsKeyword(span))
            return false;

        // Only a declaration shape counts: followed by `=`, `;`, `,` or `[` (not `(`)
        if (idx + 1 >= tokens.Count)
            return false;

        var next = tokens[idx + 1];
        if (next.IsChar(code, '=') || next.IsChar(code, ';') || next.IsChar(code, ',') || next.IsChar(code, '['))
        {
            word = span.ToString();
            return true;
        }
        return false;
    }

    private static bool StartsTopLevelDeclaration(string code, List<Token> tokens, int idx, bool isEffectFile)
    {
        var tok = tokens[idx];
        if (tok.IsChar(code, '['))
            return true;
        if (tok.Kind != TokenKind.Word)
            return false;

        var span = tok.Span(code);
        if (span is "namespace" or "shader" or "class" or "effect" or "params" or "using")
            return true;
        if (span.Equals("internal", StringComparison.Ordinal) && idx + 1 < tokens.Count && tokens[idx + 1].Is(code, "shader"))
            return true;
        if (span.Equals("partial", StringComparison.Ordinal) && idx + 1 < tokens.Count
            && (tokens[idx + 1].Is(code, "effect") || (isEffectFile && tokens[idx + 1].Is(code, "shader"))))
            return true;
        return false;
    }

    private static ScopeFrame ClassifyOpenBrace(string code, List<Token> tokens, int braceIdx, ScopeKind parentKind, int stmtStartIdx)
    {
        if (parentKind is ScopeKind.Root or ScopeKind.Namespace)
        {
            for (var i = stmtStartIdx; i < braceIdx; i++)
            {
                if (tokens[i].Kind != TokenKind.Word)
                    continue;
                var w = tokens[i].Span(code);
                if (w.Equals("namespace", StringComparison.Ordinal))
                {
                    var nsName = ReadDottedName(code, tokens, i + 1, braceIdx);
                    return new ScopeFrame { Kind = ScopeKind.Namespace, Label = $"namespace {nsName}", Name = nsName };
                }
                if (w is "shader" or "class")
                {
                    var name = i + 1 < braceIdx ? tokens[i + 1].Span(code).ToString() : "";
                    return new ScopeFrame { Kind = ScopeKind.Shader, Label = $"shader {name}", Name = name };
                }
                if (w.Equals("effect", StringComparison.Ordinal))
                {
                    var name = i + 1 < braceIdx ? tokens[i + 1].Span(code).ToString() : "";
                    return new ScopeFrame { Kind = ScopeKind.Effect, Label = $"effect {name}", Name = name };
                }
                if (w.Equals("params", StringComparison.Ordinal))
                {
                    var name = i + 1 < braceIdx ? tokens[i + 1].Span(code).ToString() : "";
                    return new ScopeFrame { Kind = ScopeKind.Params, Label = $"params {name}", Name = name };
                }
            }
        }
        else if (parentKind == ScopeKind.Initializer)
        {
            var initLine = GetLine(code, tokens[braceIdx].Start);
            return new ScopeFrame { Kind = ScopeKind.Initializer, Label = $"the block that starts on line {initLine}", Name = "" };
        }
        else if (parentKind == ScopeKind.Shader)
        {
            if (braceIdx > 0 && tokens[braceIdx - 1].IsChar(code, '='))
            {
                var initLine = GetLine(code, tokens[braceIdx].Start);
                return new ScopeFrame { Kind = ScopeKind.Initializer, Label = $"the block that starts on line {initLine}", Name = "" };
            }
            if (stmtStartIdx < braceIdx && tokens[stmtStartIdx].Kind == TokenKind.Word)
            {
                var w = tokens[stmtStartIdx].Span(code);
                if (w.Equals("cbuffer", StringComparison.Ordinal))
                {
                    var name = stmtStartIdx + 1 < braceIdx ? tokens[stmtStartIdx + 1].Span(code).ToString() : "";
                    return new ScopeFrame { Kind = ScopeKind.CBuffer, Label = $"cbuffer {name}", Name = name };
                }
                if (w.Equals("tbuffer", StringComparison.Ordinal))
                {
                    var name = stmtStartIdx + 1 < braceIdx ? tokens[stmtStartIdx + 1].Span(code).ToString() : "";
                    return new ScopeFrame { Kind = ScopeKind.TBuffer, Label = $"tbuffer {name}", Name = name };
                }
                if (w.Equals("rgroup", StringComparison.Ordinal))
                {
                    var name = stmtStartIdx + 1 < braceIdx ? tokens[stmtStartIdx + 1].Span(code).ToString() : "";
                    return new ScopeFrame { Kind = ScopeKind.RGroup, Label = $"rgroup {name}", Name = name };
                }
                if (w.Equals("struct", StringComparison.Ordinal))
                {
                    var name = stmtStartIdx + 1 < braceIdx ? tokens[stmtStartIdx + 1].Span(code).ToString() : "";
                    return new ScopeFrame { Kind = ScopeKind.Struct, Label = $"struct {name}", Name = name };
                }
            }
        }
        else if (parentKind is ScopeKind.Block or ScopeKind.Switch)
        {
            // Initializer list: `float a[3] = { 1, 2, 3 };`
            if (braceIdx > 0 && (tokens[braceIdx - 1].IsChar(code, '=') || tokens[braceIdx - 1].IsChar(code, ',') || tokens[braceIdx - 1].IsChar(code, '(')))
            {
                var initLine = GetLine(code, tokens[braceIdx].Start);
                return new ScopeFrame { Kind = ScopeKind.Initializer, Label = $"the block that starts on line {initLine}", Name = "" };
            }
            // Check if preceded by `switch (...)`
            if (braceIdx > 0 && tokens[braceIdx - 1].IsChar(code, ')'))
            {
                var openParen = FindMatchingOpenParen(code, tokens, braceIdx - 1);
                if (openParen > 0 && tokens[openParen - 1].Is(code, "switch"))
                {
                    var line = GetLine(code, tokens[openParen - 1].Start);
                    return new ScopeFrame { Kind = ScopeKind.Switch, Label = $"the switch that starts on line {line}", Name = "" };
                }
            }
        }

        var braceLine = GetLine(code, tokens[braceIdx].Start);
        return new ScopeFrame { Kind = ScopeKind.Block, Label = $"the block that starts on line {braceLine}", Name = "" };
    }

    private static void RecordCompletedDecl(List<ScopeFrame> scopes, ScopeFrame closed)
    {
        if (scopes.Count == 0)
            return;
        var parent = scopes[^1];
        if (parent.Kind is ScopeKind.Root or ScopeKind.Namespace
            && closed.Kind is ScopeKind.Shader or ScopeKind.Effect or ScopeKind.Params or ScopeKind.Namespace)
        {
            parent.LastDeclKind = closed.Kind;
            parent.LastDeclName = closed.Name;
            scopes[^1] = parent;
        }
    }

    private static string ReadDottedName(string code, List<Token> tokens, int startIdx, int limitIdx)
    {
        if (startIdx >= limitIdx)
            return "";
        var endIdx = startIdx;
        while (endIdx < limitIdx && (tokens[endIdx].Kind == TokenKind.Word || tokens[endIdx].IsChar(code, '.')))
            endIdx++;
        if (endIdx == startIdx)
            return "";
        return string.Concat(tokens.GetRange(startIdx, endIdx - startIdx).Select(t => code.Substring(t.Start, t.End - t.Start)));
    }

    private static int FindMatchingOpenParen(string code, List<Token> tokens, int closeParenIdx)
    {
        var depth = 0;
        for (var i = closeParenIdx; i >= 0; i--)
        {
            if (tokens[i].IsChar(code, ')'))
                depth++;
            else if (tokens[i].IsChar(code, '('))
            {
                depth--;
                if (depth == 0)
                    return i;
            }
        }
        return -1;
    }

    private static bool IsSwitchLabelColon(string code, List<Token> tokens, int stmtStartIdx, int colonIdx)
    {
        if (stmtStartIdx >= colonIdx)
            return false;
        return tokens[stmtStartIdx].Is(code, "case") || tokens[stmtStartIdx].Is(code, "default");
    }

    private static int FindStatementEnd(string code, List<Token> tokens, int stmtStartIdx)
    {
        var depth = 0;
        for (var i = stmtStartIdx; i < tokens.Count; i++)
        {
            if (tokens[i].IsChar(code, '{'))
            {
                if (depth == 0)
                    return i;
                depth++;
            }
            else if (tokens[i].IsChar(code, '}'))
            {
                if (depth == 0)
                    return i;
                depth--;
            }
            else if (depth == 0 && tokens[i].IsChar(code, ';'))
            {
                return i + 1;
            }
        }
        return tokens.Count;
    }

    private static int SkipTypeName(string code, List<Token> tokens, int idx, int limit)
    {
        if (idx >= limit || tokens[idx].Kind != TokenKind.Word)
            return idx;
        idx++;

        // Optional generic args `<...>`
        if (idx < limit && tokens[idx].IsChar(code, '<'))
        {
            var next = SkipBalanced(code, tokens, idx, limit, '<', '>');
            if (next > idx)
                idx = next;
        }

        // Optional array sizes `[...]`
        while (idx < limit && tokens[idx].IsChar(code, '['))
        {
            var next = SkipBalanced(code, tokens, idx, limit, '[', ']');
            if (next <= idx)
                break;
            idx = next;
        }

        return idx;
    }

    private static int SkipBalanced(string code, List<Token> tokens, int idx, int limit, char open, char close)
    {
        if (idx >= limit || !tokens[idx].IsChar(code, open))
            return idx;
        var depth = 0;
        for (var i = idx; i < limit; i++)
        {
            if (tokens[i].IsChar(code, open))
                depth++;
            else if (tokens[i].IsChar(code, close))
            {
                depth--;
                if (depth == 0)
                    return i + 1;
            }
        }
        return limit;
    }

    private static bool IsNonTypeStatementKeyword(ReadOnlySpan<char> word) => word is
        "case" or "default" or "else" or "return" or "break" or "continue" or "discard" or
        "switch" or "while" or "do" or "for" or "foreach" or "if" or "struct" or "typedef";

    private static bool IsNonTypeMemberKeyword(ReadOnlySpan<char> word) => word is
        "struct" or "cbuffer" or "tbuffer" or "rgroup" or "typedef" or
        "namespace" or "shader" or "class" or "effect" or "params" or "using";

    private static bool IsMemberModifier(ReadOnlySpan<char> word) => word is
        "stage" or "static" or "override" or "clone" or "abstract" or "inline" or
        "compose" or "stream" or "patchstream" or
        "linear" or "centroid" or "nointerpolation" or "noperspective" or "sample" or
        "extern" or "precise" or "shared" or "groupshared" or "uniform" or "volatile" or
        "const" or "row_major" or "column_major";

    private static List<Token> Tokenize(string code)
    {
        var tokens = new List<Token>(Math.Min(code.Length / 4 + 8, 4096));
        var i = 0;
        var len = code.Length;
        while (i < len)
        {
            i = ParlotSDSLHelpers.SkipLeadingTrivia(code, i, len);
            if (i >= len)
                break;

            var start = i;
            var c = code[i];
            if (c == '"')
            {
                i++;
                while (i < len && code[i] != '"' && code[i] != '\n')
                {
                    if (code[i] == '\\' && i + 1 < len)
                        i += 2;
                    else
                        i++;
                }
                if (i < len && code[i] == '"')
                    i++;
                tokens.Add(new Token(start, i, TokenKind.String));
            }
            else if (c == '_' || char.IsLetter(c))
            {
                i++;
                while (i < len && (code[i] == '_' || char.IsLetterOrDigit(code[i])))
                    i++;
                tokens.Add(new Token(start, i, TokenKind.Word));
            }
            else if (char.IsAsciiDigit(c))
            {
                i++;
                while (i < len && (code[i] == '_' || char.IsLetterOrDigit(code[i])))
                    i++;
                tokens.Add(new Token(start, i, TokenKind.Number));
            }
            else
            {
                i++;
                tokens.Add(new Token(start, i, TokenKind.Punct));
            }
        }
        return tokens;
    }

    private static int GetLine(string code, int pos)
        => code.AsSpan(0, Math.Clamp(pos, 0, code.Length)).Count('\n') + 1;

    private static bool IsHexDigit(char c)
        => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');

    private static int HexValue(char c)
    {
        if (c <= '9') return c - '0';
        if (c <= 'F') return c - 'A' + 10;
        return c - 'a' + 10;
    }

    private static ParseError CreateError(string code, int position, string message, bool isAboutToken = false)
    {
        var clamped = Math.Clamp(position, 0, code.Length);
        return new ParseError(message, new ErrorLocation(code, clamped), code.AsMemory()) { IsAboutToken = isAboutToken };
    }
}
