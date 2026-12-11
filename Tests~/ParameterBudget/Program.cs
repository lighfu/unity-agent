using System;
using System.Collections.Generic;
using AjisaiFlow.UnityAgent.Editor.Tools;
using Entry = AjisaiFlow.UnityAgent.Editor.Tools.ParameterBudget.Entry;

// CheckParameterBudget / ValidateAvatar / OptimizeParameterBudget の共通の bit 計算 (#41)。
// 数え方は VRChat SDK の GetBitWidthByType / CalcTotalCost に合わせてある。
internal static class Program
{
    private static int _checks;

    private static void Check(bool condition, string message)
    {
        _checks++;
        if (!condition) throw new Exception(message);
    }

    private static void Equal<T>(T expected, T actual, string message)
    {
        _checks++;
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
            throw new Exception($"{message}\n  expected: {expected}\n  actual:   {actual}");
    }

    private static void Main()
    {
        BitCost();
        Entries();
        Totals();
        Merge();
        BuildView();
        BakedOrigins();
        Formatting();
        Console.WriteLine($"ParameterBudget: {_checks} checks passed.");
    }

    private static void BitCost()
    {
        const int Int = ParameterBudget.TypeInt, Float = ParameterBudget.TypeFloat, Bool = ParameterBudget.TypeBool;

        Equal(1, ParameterBudget.BitCost(Bool, null), "Bool costs 1 bit.");
        Equal(1, ParameterBudget.BitCost(Bool, 8), "Bool ignores the Bit Width.");
        Equal(1, ParameterBudget.BitCost(Bool, 0), "Bool ignores a raw width of 0.");
        Equal(4, ParameterBudget.BitCost(Int, 4), "Int with width 4 costs 4.");
        Equal(8, ParameterBudget.BitCost(Float, null), "Float on an SDK without Bit Width costs 8.");
        Equal(8, ParameterBudget.BitCost(Int, null), "Int on an SDK without Bit Width costs 8.");
        Equal(2, ParameterBudget.BitCost(Int, 0), "A raw width of 0 is clamped to 2, as the SDK does.");
        Equal(8, ParameterBudget.BitCost(Int, 12), "A width over 8 is clamped to 8.");
        Equal(2, ParameterBudget.BitCost(Float, 2), "Float with width 2 costs 2.");
        Equal(8, ParameterBudget.BitCost(7, 3), "An unknown type costs 8.");
        Equal(8, ParameterBudget.BitCost(-1, null), "A missing type costs 8.");

        Equal(4, ParameterBudget.DisplayWidth(Int, 4), "Int shows its width.");
        Equal(8, ParameterBudget.DisplayWidth(Float, null), "Float without Bit Width shows 8.");
        Equal((int?)null, ParameterBudget.DisplayWidth(Bool, 8), "Bool shows no width.");
        Equal((int?)null, ParameterBudget.DisplayWidth(7, 8), "Unknown types show no width.");

        Equal("Int", ParameterBudget.TypeName(Int), "Type name Int.");
        Equal("Float", ParameterBudget.TypeName(Float), "Type name Float.");
        Equal("Bool", ParameterBudget.TypeName(Bool), "Type name Bool.");
        Equal("Unknown(7)", ParameterBudget.TypeName(7), "Type name of an unknown value.");
        Equal(Int, ParameterBudget.ValueTypeFromName("Int"), "Animator type Int.");
        Equal(Float, ParameterBudget.ValueTypeFromName("Float"), "Animator type Float.");
        Equal(Bool, ParameterBudget.ValueTypeFromName("Bool"), "Animator type Bool.");
        Equal(-1, ParameterBudget.ValueTypeFromName("Trigger"), "Trigger has no Expression Parameter type.");
        Equal(-1, ParameterBudget.ValueTypeFromName(null), "Untyped has no Expression Parameter type.");
    }

    private static void Entries()
    {
        var e = ParameterBudget.Make("Hue", ParameterBudget.TypeFloat, 4, true, true, "asset");
        Equal("Hue (Float, width 4) = 4bit [Saved] ← asset", ParameterBudget.FormatEntry(e), "Numeric entry line.");

        var b = ParameterBudget.Make("Toggle", ParameterBudget.TypeBool, 8, true, false, "asset");
        Equal("Toggle (Bool) = 1bit ← asset", ParameterBudget.FormatEntry(b), "Bool entry line has no width and no [Saved].");

        var n = ParameterBudget.Make("MA_Thing", ParameterBudget.TypeInt, null, true, null, "ModularAvatarParameters on Avatar/Gimmick");
        Equal("MA_Thing (Int, width 8) = 8bit ← ModularAvatarParameters on Avatar/Gimmick", ParameterBudget.FormatEntry(n),
            "An NDMF entry without Bit Width shows width 8 and no saved flag.");
    }

    private static void Totals()
    {
        var list = new List<Entry>
        {
            ParameterBudget.Make("a", ParameterBudget.TypeInt, 4, true, false, "asset"),
            ParameterBudget.Make("b", ParameterBudget.TypeBool, null, true, false, "asset"),
            ParameterBudget.Make("local", ParameterBudget.TypeFloat, null, false, false, "asset"),
            null,
        };
        Equal(5, ParameterBudget.TotalSyncedBits(list), "Unsynced (and null) entries are not counted.");
        Equal(0, ParameterBudget.TotalSyncedBits(null), "No entries count 0.");
    }

    private static void Merge()
    {
        var primary = new List<Entry>
        {
            ParameterBudget.Make("Shared", ParameterBudget.TypeInt, 4, true, true, "asset"),
            ParameterBudget.Make("Same", ParameterBudget.TypeBool, null, true, false, "asset"),
        };
        var extra = new List<Entry>
        {
            ParameterBudget.Make("Shared", ParameterBudget.TypeInt, null, true, null, "MA"),
            ParameterBudget.Make("Same", ParameterBudget.TypeBool, null, true, null, "MA"),
            ParameterBudget.Make("New", ParameterBudget.TypeFloat, 6, true, null, "MA1"),
            ParameterBudget.Make("New", ParameterBudget.TypeBool, null, true, null, "MA2"),
        };
        var conflicts = new List<string>();
        var merged = ParameterBudget.MergeByName(primary, extra, conflicts);

        Equal(3, merged.Count, "One entry per name.");
        Check(ReferenceEquals(primary[0], merged[0]), "The primary entry wins a name clash.");
        Equal("asset", merged[0].Origin, "The kept entry keeps its origin.");
        Equal("MA1", merged[2].Origin, "The first extra wins an extra-vs-extra clash.");
        Equal(4 + 1 + 6, ParameterBudget.TotalSyncedBits(merged), "A duplicated name counts once.");

        // "Same" matches exactly and is not reported; mismatches are, primary-vs-extra and extra-vs-extra.
        Equal(2, conflicts.Count, "Only type/bits mismatches are reported.");
        Equal("Shared: asset Int 4bit vs MA Int 8bit — counted once", conflicts[0], "Conflict line.");
        Equal("New: MA1 Float 6bit vs MA2 Bool 1bit — counted once", conflicts[1], "Extra-vs-extra conflict line.");

        var none = ParameterBudget.MergeByName(primary, extra, null);
        Equal(3, none.Count, "A null conflict list is allowed.");
        Equal(2, ParameterBudget.MergeByName(primary, null, null).Count, "No extras keeps the primary list.");
        Check(!ReferenceEquals(primary, merged), "The primary list is not modified in place.");
        Equal(2, primary.Count, "The primary list keeps its entries.");
    }

    private static void BuildView()
    {
        const int Int = ParameterBudget.TypeInt, Float = ParameterBudget.TypeFloat, Bool = ParameterBudget.TypeBool;
        var asset = new List<Entry>
        {
            ParameterBudget.Make("LocalInAsset", Int, 4, false, false, "asset"),
            ParameterBudget.Make("Kept", Float, 6, true, true, "asset"),
            ParameterBudget.Make("Retyped", Bool, null, true, false, "asset"),
            ParameterBudget.Make("StillLocal", Bool, null, false, false, "asset"),
            ParameterBudget.Make("NotInView", Int, 3, true, false, "asset"),
        };
        // NDMF's descriptor entries: MA Parameters made LocalInAsset synced; NDMF without Bit Width
        // reports Kept as 8 bits; Retyped resolved to Int; an undecided type changes nothing.
        var view = new List<Entry>
        {
            ParameterBudget.Make("LocalInAsset", Int, null, true, null, "NDMF"),
            ParameterBudget.Make("Kept", Float, null, true, null, "NDMF"),
            ParameterBudget.Make("Retyped", Int, null, true, null, "NDMF"),
            new Entry { Name = "StillLocal", Type = null, Bits = 8, Synced = false, Origin = "NDMF" },
        };
        var conflicts = new List<string>();
        var applied = ParameterBudget.ApplyBuildView(asset, view, conflicts);

        Equal(5, applied.Count, "One entry per asset entry.");
        Check(applied[0].Synced, "A local asset entry that NDMF builds synced is counted synced.");
        Equal(4, applied[0].Bits, "Same type: the asset's Bit Width stays (NDMF may not know it).");
        Equal("asset, made synced at build", applied[0].Origin, "The origin says it was made synced.");
        Check(!asset[0].Synced, "The asset entry is not modified in place.");
        Check(ReferenceEquals(asset[1], applied[1]), "An unchanged entry is kept as is.");
        Equal(6, applied[1].Bits, "NDMF's 8 bits do not replace the asset's width 6.");
        Equal("Int", applied[2].Type, "A type resolved differently takes NDMF's type.");
        Equal(8, applied[2].Bits, "... and NDMF's bits.");
        Check(ReferenceEquals(asset[3], applied[3]), "An undecided NDMF type with no sync change keeps the asset entry.");
        Check(ReferenceEquals(asset[4], applied[4]), "An entry NDMF does not report is kept.");
        Equal(4 + 6 + 8 + 3, ParameterBudget.TotalSyncedBits(applied), "Total after the build view.");
        Equal(2, conflicts.Count, "One line per changed entry.");
        Equal("LocalInAsset: local in asset but synced at build (Int 4bit) — counted synced", conflicts[0], "Made-synced line.");
        Equal("Retyped: asset Bool 1bit vs build Int 8bit — counted as built", conflicts[1], "Retyped line.");

        // Combined with the additions, as CheckParameterBudget(source='ndmf') does.
        var extra = new List<Entry> { ParameterBudget.Make("LocalInAsset", Int, null, true, null, "MA") };
        var merged = ParameterBudget.MergeByName(ParameterBudget.ApplyBuildView(asset, view, null), extra, null);
        Equal(4 + 6 + 8 + 3, ParameterBudget.TotalSyncedBits(merged), "A name in both counts once, synced.");

        Equal(5, ParameterBudget.ApplyBuildView(asset, null, null).Count, "No build view keeps the asset list.");
        Equal(0, ParameterBudget.ApplyBuildView(null, view, null).Count, "No asset gives an empty list.");
    }

    private static void BakedOrigins()
    {
        const int Int = ParameterBudget.TypeInt, Bool = ParameterBudget.TypeBool;
        var asset = new List<Entry>
        {
            ParameterBudget.Make("A", Bool, null, true, false, "asset"),
            ParameterBudget.Make("L", Int, 4, false, false, "asset"),
        };
        var additions = new List<Entry>
        {
            ParameterBudget.Make("MA_X", Int, null, true, null, "ModularAvatarParameters on Avatar/Gimmick"),
        };
        var baked = new List<Entry>
        {
            ParameterBudget.Make("A", Bool, null, true, false, "baked"),
            ParameterBudget.Make("L", Int, 4, true, false, "baked"),
            ParameterBudget.Make("MA_X", Int, 8, true, false, "baked"),
            ParameterBudget.Make("Other", Bool, null, true, false, "baked"),
        };
        ParameterBudget.AssignBakedOrigins(baked, asset, additions);
        Equal("asset", baked[0].Origin, "An asset name is 'asset'.");
        Equal("asset, made synced at build", baked[1].Origin, "A local asset name baked synced says so.");
        Equal("ModularAvatarParameters on Avatar/Gimmick", baked[2].Origin, "An NDMF addition names its component.");
        Equal("added at build", baked[3].Origin, "An unknown name falls back to 'added at build'.");

        ParameterBudget.AssignBakedOrigins(baked, asset, null);
        Equal("added at build", baked[2].Origin, "Without NDMF additions the fallback is used.");
    }

    private static void Formatting()
    {
        Equal("asset 180 / ndmf 241 (+61 bits added at build time)",
            ParameterBudget.FormatComparison(("asset", 180), ("ndmf", 241)), "Two-way comparison.");
        Equal("asset 180 / ndmf 180",
            ParameterBudget.FormatComparison(("asset", 180), ("ndmf", 180)), "Equal values have no suffix.");
        Equal("asset 180 / ndmf 241 / baked 245 (+65 bits added at build time)",
            ParameterBudget.FormatComparison(("asset", 180), ("ndmf", 241), ("baked", 245)), "Three-way comparison uses last minus first.");
        Equal("asset 180 / baked 170 (-10 bits: removed at build time)",
            ParameterBudget.FormatComparison(("asset", 180), ("baked", 170)), "A build that removes parameters shows a negative difference.");
        Check(ParameterBudget.AllEqual(("asset", 3), ("ndmf", 3)), "AllEqual on equal values.");
        Check(!ParameterBudget.AllEqual(("asset", 3), ("ndmf", 3), ("baked", 4)), "AllEqual on differing values.");

        Equal("  Remaining: 76 bits (9 Int/Float at 8bit or 76 Bool parameters).", ParameterBudget.FormatRemaining(180), "Remaining line.");
        Equal("  Remaining: 0 bits (0 Int/Float at 8bit or 0 Bool parameters).", ParameterBudget.FormatRemaining(300), "Remaining clamps at 0 over budget.");

        Check(ParameterBudget.FormatStatus(257).Contains("[Error] OVER BUDGET"), "Over 256 is an error.");
        Check(ParameterBudget.FormatStatus(256).Contains("[Warning]"), "256 of 256 is nearly full, not over.");
        Check(ParameterBudget.FormatStatus(231).Contains("[Warning]"), "Over 90% is a warning.");
        Check(ParameterBudget.FormatStatus(230).Contains("[OK]"), "Up to 90% is OK.");
        Check(ParameterBudget.FormatStatus(0).Contains("[OK]"), "Empty is OK.");

        Equal("  Usage: [==============------] 180/256 bits (70.3%)", ParameterBudget.FormatUsage(180), "Usage bar.");
        Equal("  Usage: [====================] 300/256 bits (117.2%)", ParameterBudget.FormatUsage(300), "Usage bar caps at 20 cells.");
        Equal("  Usage: [--------------------] 0/256 bits (0.0%)", ParameterBudget.FormatUsage(0), "Empty usage bar.");
    }
}
