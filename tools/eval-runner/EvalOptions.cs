using System.Globalization;
using SmartDocs.Evaluation.Runs;

namespace RagInDotNet.Tools.EvalRunner;

/// <summary>Which chat client answers the RAG prompt.</summary>
internal enum ClientKind
{
    /// <summary>The deterministic offline stand-in (no model, no key) — the CI default.</summary>
    Offline,

    /// <summary>The provider registered by <c>AddSmartDocsCore</c> from the <c>SmartDocs:Llm</c> configuration.</summary>
    Configured,
}

/// <summary>Parsed command line of the eval runner.</summary>
internal sealed record EvalOptions
{
    /// <summary>The committed baseline a <c>--gate</c> run compares against when no <c>--baseline</c> is given.</summary>
    public const string DefaultBaselinePath = "eval-baseline.json";

    public ClientKind Generator { get; init; } = ClientKind.Offline;

    public ClientKind Judge { get; init; } = ClientKind.Offline;

    /// <summary>Optional JSON file with a <c>SmartDocs:Llm</c> section, for <see cref="ClientKind.Configured"/>.</summary>
    public string? ConfigPath { get; init; }

    /// <summary>
    /// Optional JSON file with a <c>SmartDocs:Llm</c> section for the judge alone, so a
    /// different model can grade the answers than the one that wrote them. Needs
    /// <c>--judge configured</c>; without it the judge uses <see cref="ConfigPath"/>.
    /// </summary>
    public string? JudgeConfigPath { get; init; }

    public string? BaselinePath { get; init; }

    public bool Gate { get; init; }

    /// <summary>Write the baseline when it is missing, and pass. Never implied: the gate fails closed without it.</summary>
    public bool BootstrapBaseline { get; init; }

    public string? WriteBaselinePath { get; init; }

    public string? ReportPath { get; init; }

    /// <summary>Write the run as JSON Lines (schema 4: identity, then one case per line) to this path.</summary>
    public string? RecordPath { get; init; }

    /// <summary>The eval-set <c>.jsonl</c> to run; its manifest sits beside it. Defaults to the bundled smartdocs-hr set.</summary>
    public string? EvalSetPath { get; init; }

    /// <summary>Re-pin the eval set: write its manifest from the current file and exit.</summary>
    public bool WriteManifest { get; init; }

    /// <summary>The eval set this invocation runs.</summary>
    public string EffectiveEvalSetPath => EvalSetPath ?? EvalSetLoader.DefaultPath;

    public GateThresholds Thresholds { get; init; } = new();

    /// <summary>The absolute release floor (<c>--min-pass-rate</c>, <c>--min-correctness</c>); unset by default.</summary>
    public ReleaseFloor Floor { get; init; } = new();

    /// <summary>Notes about deprecated options that were accepted.</summary>
    public IReadOnlyList<string> Warnings { get; init; } = [];

    /// <summary>The baseline to compare against, if any.</summary>
    public string? EffectiveBaselinePath => BaselinePath ?? (Gate ? DefaultBaselinePath : null);

    public const string Usage =
        """
        Usage: eval-runner [options]
          --generator offline|configured   who answers the RAG prompt (default: offline)
          --judge offline|configured       who grades answer faithfulness (default: offline)
          --config <file.json>             extra configuration for 'configured' (SmartDocs:Llm section);
                                           SmartDocs__Llm__* environment variables are always read
          --judge-config <file.json>       SmartDocs:Llm for the judge only (needs --judge configured), so the
                                           judge can be a different model from the generator
          --baseline <file>                compare against this baseline
          --gate                           compare against eval-baseline.json unless --baseline is given
          --bootstrap-baseline             if the baseline file is missing, write it from this run and pass
          --write-baseline <file>          save this run as a baseline
          --report <file>                  save per-case answers, sources and verdicts as JSON
          --record <file.jsonl>            write the run record as JSON Lines while it runs (schema 4)
          --eval-set <file.jsonl>          the gold set to run (default: the bundled smartdocs-hr.jsonl);
                                           <name>.manifest.json beside it must match, or the run exits 2
          --write-manifest                 write the eval set's manifest from the file as it is now, then exit
          --max-hit-rate-drop <x>          tolerated hit-rate@K drop (default 0.02)
          --max-faithfulness-drop <x>      tolerated mean-faithfulness drop (default 0.03)
          --max-answer-rate-drop <x>       tolerated answer-rate drop (default 0)
          --max-correctness-drop <x>       tolerated mean reference-correctness drop (default 0.03)
          --recall-threshold <x>           deprecated alias of --max-hit-rate-drop
          --faithfulness-threshold <x>     deprecated alias of --max-faithfulness-drop
          --min-pass-rate <x>              release floor: block when pass / (pass + fail) is below x (0..1)
          --min-correctness <x>            release floor: block when mean correctness is below x (0..1)
                                           (the floor is absolute and checked with or without a baseline)
        Exit codes: 0 pass, 1 gate or release floor blocked, 2 invalid arguments or baseline, a case in one run only, or a judge error.
        """;

    public static bool TryParse(string[] args, out EvalOptions options, out string? error)
    {
        ArgumentNullException.ThrowIfNull(args);
        options = new EvalOptions();
        error = null;
        var thresholds = new GateThresholds();
        var floor = new ReleaseFloor();
        var warnings = new List<string>();

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            switch (arg)
            {
                case "--gate":
                    options = options with { Gate = true };
                    continue;
                case "--bootstrap-baseline":
                    options = options with { BootstrapBaseline = true };
                    continue;
                case "--write-manifest":
                    options = options with { WriteManifest = true };
                    continue;
            }

            if (i + 1 >= args.Length)
            {
                error = IsKnownValueOption(arg) ? $"{arg} needs a value." : $"Unknown option '{arg}'.";
                return false;
            }
            var value = args[++i];
            switch (arg)
            {
                case "--generator":
                case "--judge":
                    if (!TryParseKind(value, out var kind))
                    {
                        error = $"{arg} must be 'offline' or 'configured', not '{value}'.";
                        return false;
                    }
                    options = arg == "--generator" ? options with { Generator = kind } : options with { Judge = kind };
                    break;
                case "--config":
                    options = options with { ConfigPath = value };
                    break;
                case "--judge-config":
                    options = options with { JudgeConfigPath = value };
                    break;
                case "--min-pass-rate":
                case "--min-correctness":
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var minimum)
                        || double.IsNaN(minimum) || minimum < 0 || minimum > 1)
                    {
                        error = $"{arg} needs a number between 0 and 1, not '{value}'.";
                        return false;
                    }
                    floor = arg == "--min-pass-rate" ? floor with { MinPassRate = minimum } : floor with { MinCorrectness = minimum };
                    break;
                case "--baseline":
                    options = options with { BaselinePath = value };
                    break;
                case "--write-baseline":
                    options = options with { WriteBaselinePath = value };
                    break;
                case "--report":
                    options = options with { ReportPath = value };
                    break;
                case "--record":
                    options = options with { RecordPath = value };
                    break;
                case "--eval-set":
                    options = options with { EvalSetPath = value };
                    break;
                case "--max-hit-rate-drop":
                case "--recall-threshold":
                case "--max-faithfulness-drop":
                case "--faithfulness-threshold":
                case "--max-answer-rate-drop":
                case "--max-correctness-drop":
                    if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                        || number < 0 || double.IsNaN(number))
                    {
                        error = $"{arg} needs a non-negative number, not '{value}'.";
                        return false;
                    }
                    thresholds = arg switch
                    {
                        "--max-hit-rate-drop" or "--recall-threshold" => thresholds with { MaxHitRateDrop = number },
                        "--max-faithfulness-drop" or "--faithfulness-threshold" => thresholds with { MaxFaithfulnessDrop = number },
                        "--max-correctness-drop" => thresholds with { MaxCorrectnessDrop = number },
                        _ => thresholds with { MaxAnswerRateDrop = number },
                    };
                    if (arg == "--recall-threshold")
                    {
                        warnings.Add("--recall-threshold is deprecated: it always compared hit-rate@K. Use --max-hit-rate-drop.");
                    }
                    else if (arg == "--faithfulness-threshold")
                    {
                        warnings.Add("--faithfulness-threshold is deprecated. Use --max-faithfulness-drop.");
                    }
                    break;
                default:
                    error = $"Unknown option '{arg}'.";
                    return false;
            }
        }

        if (options.JudgeConfigPath is not null && options.Judge != ClientKind.Configured)
        {
            error = "--judge-config needs --judge configured.";
            return false;
        }

        options = options with { Thresholds = thresholds, Floor = floor, Warnings = warnings };
        return true;
    }

    private static bool IsKnownValueOption(string arg) => arg is "--generator" or "--judge" or "--config" or "--judge-config"
        or "--min-pass-rate" or "--min-correctness"
        or "--baseline" or "--write-baseline" or "--report" or "--record" or "--eval-set" or "--max-hit-rate-drop" or "--recall-threshold"
        or "--max-faithfulness-drop" or "--faithfulness-threshold" or "--max-answer-rate-drop"
        or "--max-correctness-drop";

    private static bool TryParseKind(string value, out ClientKind kind)
    {
        switch (value.ToLowerInvariant())
        {
            case "offline":
                kind = ClientKind.Offline;
                return true;
            case "configured":
                kind = ClientKind.Configured;
                return true;
            default:
                kind = default;
                return false;
        }
    }
}
