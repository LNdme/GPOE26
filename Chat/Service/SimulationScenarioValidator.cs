using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Chat.Service;

public sealed record SimulationValidationResult(
    bool Valid,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings,
    string? NormalizedJson = null,
    string? MarkdownBlock = null);

/// <summary>
/// Validateur strict et déterministe des scénarios de simulation GPOE26 (parité exacte avec GPOE26.UI/wwwroot/gpoe-labs.js).
/// Vérifie le schéma des 5 laboratoires (dc-circuit, transient, young, qubit, plot), les cartes predict et check,
/// ainsi que la grammaire complète et l'évaluabilité numérique des expressions mathématiques `plot`.
/// </summary>
public static partial class SimulationScenarioValidator
{
    public const int MaxJsonBytes = 32 * 1024;
    private const int MaxExpressionLength = 240;

    private static readonly HashSet<string> SupportedTypes = new(StringComparer.Ordinal)
    {
        "dc-circuit", "transient", "young", "qubit", "plot"
    };

    private static readonly Dictionary<string, Func<double, double>> MathFunctions = new(StringComparer.Ordinal)
    {
        ["sin"] = Math.Sin,
        ["cos"] = Math.Cos,
        ["tan"] = Math.Tan,
        ["asin"] = Math.Asin,
        ["acos"] = Math.Acos,
        ["atan"] = Math.Atan,
        ["sinh"] = Math.Sinh,
        ["cosh"] = Math.Cosh,
        ["tanh"] = Math.Tanh,
        ["exp"] = Math.Exp,
        ["ln"] = Math.Log,
        ["log"] = Math.Log10,
        ["sqrt"] = Math.Sqrt,
        ["abs"] = Math.Abs,
        ["floor"] = Math.Floor,
        ["ceil"] = Math.Ceiling,
        ["sign"] = x => Math.Sign(x)
    };

    /// <summary>Valide un JSON de scénario brut ou un bloc Markdown ```simulation ... ```.</summary>
    public static SimulationValidationResult Validate(string? rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput))
            return Invalid("Le scénario de simulation est vide.");

        var trimmed = UnwrapFence(rawInput.Trim());
        if (System.Text.Encoding.UTF8.GetByteCount(trimmed) > MaxJsonBytes)
            return Invalid($"Le scénario dépasse la limite autorisée ({MaxJsonBytes} octets).");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(trimmed, new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException ex)
        {
            return Invalid($"JSON invalide : {ex.Message}");
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return Invalid("Le scénario de simulation doit être un objet JSON.");

            var errors = new List<string>();
            var warnings = new List<string>();

            if (!root.TryGetProperty("type", out var typeEl) || typeEl.ValueKind != JsonValueKind.String)
            {
                errors.Add("Champ obligatoire 'type' manquant (attendu : dc-circuit, transient, young, qubit ou plot).");
                return new SimulationValidationResult(false, errors, warnings);
            }

            var type = typeEl.GetString()?.Trim() ?? "";
            if (!SupportedTypes.Contains(type))
            {
                errors.Add($"Type de simulation inconnu : '{type}'. Types pris en charge : dc-circuit, transient, young, qubit, plot.");
                return new SimulationValidationResult(false, errors, warnings);
            }

            if (root.TryGetProperty("title", out var titleEl))
            {
                if (titleEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(titleEl.GetString()))
                    errors.Add("Le champ 'title' doit être une chaîne non vide.");
            }
            else
            {
                warnings.Add("Champ 'title' absent : le laboratoire utilisera le titre générique 'Simulation'.");
            }

            if (root.TryGetProperty("caption", out var captionEl) && captionEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
                errors.Add("Le champ 'caption' doit être une chaîne de caractères.");

            switch (type)
            {
                case "dc-circuit":
                    ValidateDcCircuit(root, errors, warnings);
                    break;
                case "transient":
                    ValidateTransient(root, errors, warnings);
                    break;
                case "young":
                    ValidateYoung(root, errors, warnings);
                    break;
                case "qubit":
                    ValidateQubit(root, errors, warnings);
                    break;
                case "plot":
                    ValidatePlot(root, errors, warnings);
                    break;
            }

            if (root.TryGetProperty("predict", out var predictEl) && predictEl.ValueKind != JsonValueKind.Null)
                ValidatePredict(predictEl, errors, warnings);

            if (root.TryGetProperty("check", out var checkEl) && checkEl.ValueKind != JsonValueKind.Null)
                ValidateCheck(checkEl, errors, warnings);

            if (errors.Count > 0)
                return new SimulationValidationResult(false, errors, warnings);

            var normalized = JsonSerializer.Serialize(root, new JsonSerializerOptions { WriteIndented = false });
            var markdownBlock = $"```simulation\n{normalized}\n```";
            return new SimulationValidationResult(true, errors, warnings, normalized, markdownBlock);
        }
    }

    private static void ValidateDcCircuit(JsonElement root, List<string> errors, List<string> warnings)
    {
        if (root.TryGetProperty("topology", out var topEl))
        {
            if (topEl.ValueKind != JsonValueKind.String || topEl.GetString() is not ("parallel" or "series"))
                errors.Add("dc-circuit.topology doit valoir 'parallel' ou 'series'.");
        }

        ValidateOptionalRange(root, "branches", 1, 3, integerOnly: true, errors, warnings);
        ValidateOptionalRange(root, "voltage", 1, 48, integerOnly: false, errors, warnings);
        ValidateOptionalRange(root, "R1", 10, 1000, integerOnly: false, errors, warnings);
        ValidateOptionalRange(root, "R2", 10, 1000, integerOnly: false, errors, warnings);
        ValidateOptionalRange(root, "R3", 10, 1000, integerOnly: false, errors, warnings);
    }

    private static void ValidateTransient(JsonElement root, List<string> errors, List<string> warnings)
    {
        if (root.TryGetProperty("kind", out var kindEl))
        {
            if (kindEl.ValueKind != JsonValueKind.String || kindEl.GetString() is not ("RC" or "RL" or "RLC"))
                errors.Add("transient.kind doit valoir 'RC', 'RL' ou 'RLC'.");
        }

        ValidateOptionalRange(root, "voltage", 1, 24, integerOnly: false, errors, warnings);
        ValidateOptionalRange(root, "R", 10, 10000, integerOnly: false, errors, warnings);
        ValidateOptionalRange(root, "C", 1, 1000, integerOnly: false, errors, warnings);
        ValidateOptionalRange(root, "L", 1, 2000, integerOnly: false, errors, warnings);
    }

    private static void ValidateYoung(JsonElement root, List<string> errors, List<string> warnings)
    {
        ValidateOptionalRange(root, "slit", 1, 8, integerOnly: false, errors, warnings);
        ValidateOptionalRange(root, "visibility", 0, 1, integerOnly: false, errors, warnings);
    }

    private static void ValidateQubit(JsonElement root, List<string> errors, List<string> warnings)
    {
        ValidateOptionalRange(root, "theta", 0, 180, integerOnly: false, errors, warnings);
        ValidateOptionalRange(root, "phi", 0, 360, integerOnly: false, errors, warnings);
    }

    private static void ValidatePlot(JsonElement root, List<string> errors, List<string> warnings)
    {
        var expr = GetOptionalString(root, "expr", errors);
        var expr2 = GetOptionalString(root, "expr2", errors);
        if (string.IsNullOrWhiteSpace(expr) && string.IsNullOrWhiteSpace(expr2))
        {
            errors.Add("plot exige au moins une expression non vide dans 'expr' ou 'expr2'.");
            return;
        }

        var xmin = GetOptionalFiniteNumber(root, "xmin", -10, errors);
        var xmax = GetOptionalFiniteNumber(root, "xmax", 10, errors);
        if (xmax <= xmin)
            errors.Add($"plot : xmax ({xmax}) doit être strictement supérieur à xmin ({xmin}).");

        var hasYmin = root.TryGetProperty("ymin", out var yminEl) && yminEl.ValueKind != JsonValueKind.Null;
        var hasYmax = root.TryGetProperty("ymax", out var ymaxEl) && ymaxEl.ValueKind != JsonValueKind.Null;
        double? ymin = hasYmin ? ReadFiniteNumber(yminEl, "ymin", errors) : null;
        double? ymax = hasYmax ? ReadFiniteNumber(ymaxEl, "ymax", errors) : null;
        if (ymin is not null && ymax is not null && ymax <= ymin)
            errors.Add($"plot : ymax ({ymax}) doit être strictement supérieur à ymin ({ymin}).");

        var env = new Dictionary<string, double>(StringComparer.Ordinal);
        if (root.TryGetProperty("params", out var paramsEl) && paramsEl.ValueKind != JsonValueKind.Null)
        {
            if (paramsEl.ValueKind != JsonValueKind.String)
                errors.Add("plot.params doit être une chaîne (ex. \"a:0.5:3:1, b:1:5:2\").");
            else
                ParsePlotParams(paramsEl.GetString() ?? "", env, errors, warnings);
        }

        var allowedVariables = new HashSet<string>(env.Keys, StringComparer.Ordinal) { "x" };
        if (!string.IsNullOrWhiteSpace(expr))
            ValidateExpression("expr", expr, allowedVariables, env, xmin, xmax, errors, warnings);
        if (!string.IsNullOrWhiteSpace(expr2))
            ValidateExpression("expr2", expr2, allowedVariables, env, xmin, xmax, errors, warnings);
    }

    private static void ParsePlotParams(string raw, Dictionary<string, double> env, List<string> errors, List<string> warnings)
    {
        var entries = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length > 6)
            warnings.Add("plot.params contient plus de 6 curseurs : l'interface peut devenir chargée.");

        foreach (var part in entries)
        {
            var fields = part.Split(':').Select(s => s.Trim()).ToArray();
            if (fields.Length is < 3 or > 4)
            {
                errors.Add($"Curseur invalide '{part}' : format attendu 'nom:min:max' ou 'nom:min:max:valeur'.");
                continue;
            }

            var name = fields[0];
            if (!ParamNameRegex().IsMatch(name))
            {
                errors.Add($"Nom de paramètre invalide '{name}' dans '{part}'.");
                continue;
            }
            if (name is "x" or "pi" || MathFunctions.ContainsKey(name))
            {
                errors.Add($"Nom de paramètre réservé '{name}' dans '{part}'.");
                continue;
            }
            if (!double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var min) || !double.IsFinite(min) ||
                !double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var max) || !double.IsFinite(max))
            {
                errors.Add($"Bornes numériques invalides dans le curseur '{part}'.");
                continue;
            }
            if (max <= min)
            {
                errors.Add($"Le curseur '{name}' exige max ({max}) > min ({min}).");
                continue;
            }

            var value = (min + max) / 2.0;
            if (fields.Length == 4)
            {
                if (!double.TryParse(fields[3], NumberStyles.Float, CultureInfo.InvariantCulture, out value) || !double.IsFinite(value))
                {
                    errors.Add($"Valeur initiale invalide dans le curseur '{part}'.");
                    continue;
                }
                if (value < min || value > max)
                {
                    errors.Add($"La valeur initiale ({value}) du curseur '{name}' doit être dans [{min}, {max}].");
                    continue;
                }
            }

            if (!env.TryAdd(name, value))
                errors.Add($"Paramètre dupliqué '{name}' dans plot.params.");
        }
    }

    private static void ValidateExpression(
        string fieldName,
        string expr,
        HashSet<string> allowedVariables,
        Dictionary<string, double> paramValues,
        double xmin,
        double xmax,
        List<string> errors,
        List<string> warnings)
    {
        if (expr.Length > MaxExpressionLength)
        {
            errors.Add($"plot.{fieldName} dépasse {MaxExpressionLength} caractères.");
            return;
        }

        if (!TryCompileExpression(expr, allowedVariables, out var fn, out var parseError))
        {
            errors.Add($"plot.{fieldName} invalide : {parseError}");
            return;
        }

        if (xmax <= xmin) return;

        var evalEnv = new Dictionary<string, double>(paramValues, StringComparer.Ordinal);
        var finiteSamples = 0;
        const int sampleCount = 11;
        for (var i = 0; i < sampleCount; i++)
        {
            evalEnv["x"] = xmin + (xmax - xmin) * i / (sampleCount - 1);
            var y = fn!(evalEnv);
            if (double.IsFinite(y)) finiteSamples++;
        }

        if (finiteSamples == 0)
            warnings.Add($"plot.{fieldName} ne produit aucune valeur finie sur [{xmin}, {xmax}] avec les paramètres initiaux.");
    }

    private static void ValidatePredict(JsonElement predictEl, List<string> errors, List<string> warnings)
    {
        if (predictEl.ValueKind != JsonValueKind.Object)
        {
            errors.Add("Le champ 'predict' doit être un objet JSON.");
            return;
        }

        if (!predictEl.TryGetProperty("question", out var qEl) || qEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(qEl.GetString()))
            errors.Add("predict.question est obligatoire et doit être non vide.");

        var optionCount = 0;
        if (!predictEl.TryGetProperty("options", out var optEl) || optEl.ValueKind != JsonValueKind.Array)
        {
            errors.Add("predict.options doit être un tableau contenant au moins 2 choix.");
        }
        else
        {
            optionCount = optEl.GetArrayLength();
            if (optionCount < 2)
                errors.Add("predict.options doit contenir au moins 2 choix.");
            var index = 0;
            foreach (var item in optEl.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(item.GetString()))
                    errors.Add($"predict.options[{index}] doit être une chaîne non vide.");
                index++;
            }
        }

        if (!predictEl.TryGetProperty("answer", out var ansEl) || ansEl.ValueKind != JsonValueKind.Number || !ansEl.TryGetInt32(out var answerIndex))
        {
            errors.Add("predict.answer doit être un entier (indice 0-based dans predict.options).");
        }
        else if (optionCount > 0 && (answerIndex < 0 || answerIndex >= optionCount))
        {
            errors.Add($"predict.answer ({answerIndex}) est hors bornes pour {optionCount} options (attendu : 0..{optionCount - 1}).");
        }

        if (predictEl.TryGetProperty("explain", out var expEl) && expEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            errors.Add("predict.explain doit être une chaîne de caractères.");
        else if (!predictEl.TryGetProperty("explain", out _))
            warnings.Add("predict.explain est absent : une courte explication aide l'utilisateur après sa prédiction.");
    }

    private static void ValidateCheck(JsonElement checkEl, List<string> errors, List<string> warnings)
    {
        if (checkEl.ValueKind != JsonValueKind.Object)
        {
            errors.Add("Le champ 'check' doit être un objet JSON.");
            return;
        }

        if (!checkEl.TryGetProperty("question", out var qEl) || qEl.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(qEl.GetString()))
            errors.Add("check.question est obligatoire et doit être non vide.");

        if (!checkEl.TryGetProperty("answer", out var ansEl) || ReadFiniteNumber(ansEl, "check.answer", errors) is null)
        {
            if (!checkEl.TryGetProperty("answer", out _))
                errors.Add("check.answer est obligatoire et doit être un nombre fini.");
        }

        if (checkEl.TryGetProperty("tolerance", out var tolEl) && tolEl.ValueKind != JsonValueKind.Null)
        {
            var tol = ReadFiniteNumber(tolEl, "check.tolerance", errors);
            if (tol is < 0 or > 1)
                errors.Add("check.tolerance doit être compris entre 0 et 1 (ex. 0.02 pour ±2 %).");
        }

        if (checkEl.TryGetProperty("unit", out var unitEl) && unitEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            errors.Add("check.unit doit être une chaîne de caractères.");
        if (checkEl.TryGetProperty("hint", out var hintEl) && hintEl.ValueKind is not (JsonValueKind.String or JsonValueKind.Null))
            errors.Add("check.hint doit être une chaîne de caractères.");
    }

    private static void ValidateOptionalRange(
        JsonElement root, string name, double min, double max, bool integerOnly,
        List<string> errors, List<string> warnings)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return;

        var value = ReadFiniteNumber(el, name, errors);
        if (value is null) return;

        if (integerOnly && Math.Abs(value.Value - Math.Round(value.Value)) > 1e-9)
            errors.Add($"Le champ '{name}' doit être un entier.");

        if (value.Value < min || value.Value > max)
            errors.Add($"Le champ '{name}' ({value.Value}) doit être compris dans [{min}, {max}].");
    }

    private static string? GetOptionalString(JsonElement root, string name, List<string> errors)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return null;
        if (el.ValueKind != JsonValueKind.String)
        {
            errors.Add($"Le champ '{name}' doit être une chaîne de caractères.");
            return null;
        }
        return el.GetString();
    }

    private static double GetOptionalFiniteNumber(JsonElement root, string name, double fallback, List<string> errors)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind == JsonValueKind.Null)
            return fallback;
        return ReadFiniteNumber(el, name, errors) ?? fallback;
    }

    private static double? ReadFiniteNumber(JsonElement el, string name, List<string> errors)
    {
        if (el.ValueKind != JsonValueKind.Number || !el.TryGetDouble(out var value) || !double.IsFinite(value))
        {
            errors.Add($"Le champ '{name}' doit être un nombre fini.");
            return null;
        }
        return value;
    }

    private static SimulationValidationResult Invalid(string error) =>
        new(false, [error], []);

    private static string UnwrapFence(string input)
    {
        var match = SimulationFenceRegex().Match(input);
        return match.Success ? match.Groups[1].Value.Trim() : input;
    }

    // ─── Parseur récursif exact d'expressions `plot` (parité gpoe-labs.js:581-646) ───

    internal static bool TryCompileExpression(
        string expr,
        HashSet<string> allowedVariables,
        out Func<IReadOnlyDictionary<string, double>, double>? compiled,
        out string? error)
    {
        compiled = null;
        error = null;

        var tokens = new List<string>();
        var cursor = 0;
        foreach (Match match in ExprTokenRegex().Matches(expr))
        {
            var gap = expr[cursor..match.Index];
            if (!string.IsNullOrWhiteSpace(gap))
            {
                error = $"Caractère non reconnu dans l'expression : '{gap.Trim()}'.";
                return false;
            }
            tokens.Add(match.Value);
            cursor = match.Index + match.Length;
        }

        if (cursor < expr.Length && !string.IsNullOrWhiteSpace(expr[cursor..]))
        {
            error = $"Caractère non reconnu dans l'expression : '{expr[cursor..].Trim()}'.";
            return false;
        }

        if (tokens.Count == 0)
        {
            error = "Expression vide.";
            return false;
        }

        var pos = 0;
        string? Peek() => pos < tokens.Count ? tokens[pos] : null;
        string Take() => tokens[pos++];

        try
        {
            var ast = ParseAddSub();
            if (pos != tokens.Count)
            {
                error = $"Jeton inattendu '{tokens[pos]}' (la multiplication implicite comme '2x' n'est pas prise en charge : écris '2*x').";
                return false;
            }
            compiled = ast;
            return true;
        }
        catch (FormatException ex)
        {
            error = ex.Message;
            return false;
        }

        Func<IReadOnlyDictionary<string, double>, double> ParseAddSub()
        {
            var left = ParseMulDiv();
            while (Peek() is "+" or "-")
            {
                var op = Take();
                var right = ParseMulDiv();
                var prev = left;
                left = op == "+" ? env => prev(env) + right(env) : env => prev(env) - right(env);
            }
            return left;
        }

        Func<IReadOnlyDictionary<string, double>, double> ParseMulDiv()
        {
            var left = ParseUnary();
            while (Peek() is "*" or "/")
            {
                var op = Take();
                var right = ParseUnary();
                var prev = left;
                left = op == "*" ? env => prev(env) * right(env) : env => prev(env) / right(env);
            }
            return left;
        }

        Func<IReadOnlyDictionary<string, double>, double> ParseUnary()
        {
            if (Peek() == "+") { Take(); return ParseUnary(); }
            if (Peek() == "-") { Take(); var inner = ParseUnary(); return env => -inner(env); }
            return ParsePower();
        }

        Func<IReadOnlyDictionary<string, double>, double> ParsePower()
        {
            var baseExpr = ParsePrimary();
            if (Peek() == "^")
            {
                Take();
                var exponent = ParseUnary();
                return env => Math.Pow(baseExpr(env), exponent(env));
            }
            return baseExpr;
        }

        Func<IReadOnlyDictionary<string, double>, double> ParsePrimary()
        {
            var token = Peek() ?? throw new FormatException("Expression incomplète.");
            if (token == "(")
            {
                Take();
                var inner = ParseAddSub();
                if (TakeIf(")") is false)
                    throw new FormatException("Parenthèse fermante ')' manquante.");
                return inner;
            }

            if (NumberTokenRegex().IsMatch(token))
            {
                Take();
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var num) || !double.IsFinite(num))
                    throw new FormatException($"Nombre invalide '{token}'.");
                return _ => num;
            }

            if (IdentifierTokenRegex().IsMatch(token))
            {
                Take();
                if (Peek() == "(")
                {
                    if (!MathFunctions.TryGetValue(token, out var mathFn))
                        throw new FormatException($"Fonction inconnue '{token}'. Fonctions autorisées : {string.Join(", ", MathFunctions.Keys)}.");
                    Take(); // '('
                    var arg = ParseAddSub();
                    if (!TakeIf(")"))
                        throw new FormatException($"Parenthèse fermante ')' attendue après l'argument unique de '{token}(...)'.");
                    return env => mathFn(arg(env));
                }

                if (token == "pi") return _ => Math.PI;
                if (token == "e" && !allowedVariables.Contains("e")) return _ => Math.E;
                if (allowedVariables.Contains(token)) return env => env.TryGetValue(token, out var v) ? v : double.NaN;
                throw new FormatException($"Variable inconnue '{token}' (non déclarée dans 'params' ; autorisées : {string.Join(", ", allowedVariables)}).");
            }

            throw new FormatException($"Jeton inattendu '{token}'.");
        }

        bool TakeIf(string expected)
        {
            if (Peek() != expected) return false;
            pos++;
            return true;
        }
    }

    [GeneratedRegex(@"^```(?:simulation|json)?\s*\n([\s\S]*?)\n?```$", RegexOptions.IgnoreCase)]
    private static partial Regex SimulationFenceRegex();

    [GeneratedRegex(@"^[a-zA-Zα-ωΑ-Ω_]\w{0,15}$")]
    private static partial Regex ParamNameRegex();

    [GeneratedRegex(@"\d+\.?\d*(?:[eE][-+]?\d+)?|\.\d+|[a-zA-Zα-ωΑ-Ω_]\w*|[-+*/^(),]")]
    private static partial Regex ExprTokenRegex();

    [GeneratedRegex(@"^(?:\d+\.?\d*(?:[eE][-+]?\d+)?|\.\d+)$")]
    private static partial Regex NumberTokenRegex();

    [GeneratedRegex(@"^[a-zA-Zα-ωΑ-Ω_]\w*$")]
    private static partial Regex IdentifierTokenRegex();
}
