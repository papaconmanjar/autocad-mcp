using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Runtime;

namespace ClaudeBridge;

/// <summary>eval_lisp, execute_csharp.</summary>
internal static partial class Tools
{
    static void RegisterScripting()
    {
        // acedEvaluateLisp only works in command context.
        Add("eval_lisp", Mode.Write, EvalLisp, commandContext: true);
        // Compiled on the socket thread (Prepare) so the AutoCAD UI does not freeze while Roslyn works.
        Add("execute_csharp", Mode.Write, c => CSharpRunner.Run(c), prepare: p => CSharpRunner.Compile(p));
    }

    [DllImport("accore.dll", CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode,
        EntryPoint = "?acedEvaluateLisp@@YAHPEB_WAEAPEAUresbuf@@@Z")]
    static extern int acedEvaluateLisp(string expression, out IntPtr result);

    static JsonNode EvalLisp(Ctx c)
    {
        if (!Config.AllowLisp) throw new BridgeException("eval_lisp is disabled (AUTOCAD_MCP_ALLOW_LISP=0).");
        var expr = c.P.Str("expression");
        CheckBalanced(expr);
        // Errors come back as data instead of "; error:" on the command line. The status code of
        // acedEvaluateLisp is not a reliable success flag, so the marker string tells us the outcome.
        var wrapped = "((lambda (r) (if (vl-catch-all-error-p r) (list \"#ERR\" (vl-catch-all-error-message r)) (list \"#OK\" r)))"
                      + " (vl-catch-all-apply (function (lambda () " + expr + "\n))))";
        CheckBalanced(wrapped);
        acedEvaluateLisp(wrapped, out var ptr);
        if (ptr == IntPtr.Zero)
            throw new BridgeException("AutoLISP returned nothing (the expression could not be read or evaluated).");
        using var rb = (ResultBuffer)DisposableWrapper.Create(typeof(ResultBuffer), ptr, true);
        var values = rb.AsArray();
        // A top-level list may come back with or without the enclosing ListBegin/ListEnd.
        int i = 0;
        var items = new JsonArray();
        while (i < values.Length) items.Add(LispValue(c, values, ref i));
        var outcome = items is [JsonArray inner] ? inner : items;
        var marker = outcome.Count > 0 && outcome[0] is JsonValue mv && mv.TryGetValue(out string? ms) ? ms : null;
        if (marker is not ("#OK" or "#ERR"))
            throw new BridgeException("Unexpected AutoLISP result: " + string.Join(" ", Array.ConvertAll(values, v => $"{v.TypeCode}:{v.Value}")));
        var value = outcome.Count > 1 ? outcome[1]?.DeepClone() : null;
        if (marker == "#ERR") throw new BridgeException("AutoLISP error: " + value);
        return new JsonObject { ["result"] = value };
    }

    /// <summary>Unbalanced parentheses would leave AutoLISP waiting for more input at the command line.</summary>
    static void CheckBalanced(string expr)
    {
        int depth = 0;
        bool inString = false;
        for (int i = 0; i < expr.Length; i++)
        {
            char ch = expr[i];
            if (inString)
            {
                if (ch == '\\') i++;
                else if (ch == '"') inString = false;
                continue;
            }
            switch (ch)
            {
                case '"': inString = true; break;
                case ';':
                    while (i < expr.Length && expr[i] != '\n') i++;  // comment to end of line
                    break;
                case '(': depth++; break;
                case ')':
                    if (--depth < 0) throw new BridgeException("Unbalanced parentheses: too many ')'.");
                    break;
            }
        }
        if (inString) throw new BridgeException("Unterminated string in the AutoLISP expression.");
        if (depth != 0) throw new BridgeException($"Unbalanced parentheses: {depth} '(' not closed.");
    }

    /// <summary>Converts one LISP value (atom or list) starting at values[i] into JSON.</summary>
    static JsonNode? LispValue(Ctx c, TypedValue[] values, ref int i)
    {
        var tv = values[i++];
        switch ((LispDataType)tv.TypeCode)
        {
            case LispDataType.ListBegin:
                var list = new JsonArray();
                while (i < values.Length)
                {
                    var code = (LispDataType)values[i].TypeCode;
                    if (code == LispDataType.ListEnd) { i++; break; }
                    if (code == LispDataType.DottedPair)
                    {
                        // (a . b): the cdr precedes the DottedPair marker
                        i++;
                        return new JsonObject { ["car"] = list.Count > 0 ? list[0]?.DeepClone() : null, ["cdr"] = list.Count > 1 ? list[1]?.DeepClone() : null };
                    }
                    list.Add(LispValue(c, values, ref i));
                }
                return list;
            case LispDataType.Nil:
            case LispDataType.None:
            case LispDataType.Void:
                return null;
            case LispDataType.T_atom:
                return true;
            case LispDataType.Point2d:
                return J.Arr((Autodesk.AutoCAD.Geometry.Point2d)tv.Value);
            case LispDataType.Point3d:
                return J.Arr((Autodesk.AutoCAD.Geometry.Point3d)tv.Value);
            case LispDataType.ObjectId:
                return new JsonObject { ["ename"] = ((ObjectId)tv.Value).Handle.ToString() };
            case LispDataType.SelectionSet:
                return new JsonObject { ["selection_set"] = tv.Value?.ToString() };
            case LispDataType.Double:
            case LispDataType.Angle:
            case LispDataType.Orientation:
                return J.N(Convert.ToDouble(tv.Value));
            case LispDataType.Int16:
            case LispDataType.Int32:
                return Convert.ToInt64(tv.Value);
            default:
                return tv.Value?.ToString();
        }
    }
}
