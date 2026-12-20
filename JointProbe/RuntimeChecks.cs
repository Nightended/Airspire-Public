using System;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Numerics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace AirspireSyntheticEntry;

public static class RuntimeChecks
{
    // Keep external member references out of the dispatcher. Mono can resolve
    // all tokens in a method before it executes the first instruction.
    public static void Check(int input, Action<int> stage, Action<string> log)
        => RunAll(input, stage, log, Run);

    internal static void RunAll(int input, Action<int> stage, Action<string> log,
        Func<int, int, Action<string>, bool> run)
    {
        var failures = new List<Exception>();
        for (int i = 1; i <= 12; i++)
        {
            stage(i);
            string target = Targets[i - 1];
            void Attempt(string signature)
            {
                target = signature;
                log("TRY " + signature);
            }
            Attempt(target);
            try
            {
                if (!run(i, input, Attempt)) throw new InvalidOperationException("Unexpected result");
                log($"PASS {i}");
            }
            catch (Exception ex)
            {
                var failure = new InvalidOperationException($"#{i} target: {target}", ex);
                failure.Data["BCL.Index"] = i;
                failures.Add(failure);
                if (ex.GetBaseException() is MissingMethodException missing)
                    log("MissingMethodException.Message: " + missing.Message);
                log($"FAIL 0x{ex.HResult:X8} {failure}");
            }
        }
        if (failures.Count != 0) throw new AggregateException("BCL", failures);
        stage(13);
    }

    private static readonly string[] Targets = {
        "System.Collections.Immutable.ImmutableArray.Create<int>(int, int)",
        "System.ComponentModel.DescriptionAttribute..ctor(string) / get_Description()",
        "System.Console.get_Out()",
        "System.Data.DataException..ctor(string) / get_Message()",
        "System.Diagnostics.ProcessStartInfo..ctor() / set_FileName(string) / get_FileName()",
        "System.OperatingSystem.IsWindows() / System.IO.DriveInfo..ctor(string) / get_Name()",
        "System.Net.Http.HttpMethod.get_Get() / get_Method()",
        "System.Net.IPAddress.Loopback.ToString()",
        "System.Numerics.BigInteger.Pow(BigInteger, int) / int conversions",
        "System.Text.Encodings.Web.HtmlEncoder.get_Default() / Encode(string)",
        "System.Text.Json.JsonDocument.Parse(string, JsonDocumentOptions) / get_RootElement() / get_Item(int) / GetInt32() / Dispose()",
        "System.Text.RegularExpressions.Regex.IsMatch(string, string)",
    };

    internal static bool Run(int i, int x, Action<string> attempt) => i switch
    {
        1 => Immutable(x, attempt),
        2 => Description(x),
        3 => Output(x),
        4 => Data(x),
        5 => Process(x),
        6 => Drive(x),
        7 => Http(x),
        8 => Address(x),
        9 => Power(x),
        10 => Encoder(x),
        11 => Json(x),
        12 => Pattern(x),
        _ => throw new ArgumentOutOfRangeException(nameof(i))
    };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Immutable(int x, Action<string> attempt)
    {
        var pair = CreatePair(x);
        attempt("System.Collections.Immutable.ImmutableArray<int>.get_Item(int)");
        return ReadItem(pair) == x + 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ImmutableArray<int> CreatePair(int x) => ImmutableArray.Create(x, x + 1);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int ReadItem(ImmutableArray<int> pair) => pair[1];

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Description(int x) =>
        new DescriptionAttribute("lab").Description == "lab";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Output(int x) =>
        Console.Out != null;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Data(int x) =>
        new DataException("lab").Message == "lab";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Process(int x) =>
        new ProcessStartInfo { FileName = "lab" }.FileName == "lab";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Drive(int x) =>
        new DriveInfo(OperatingSystem.IsWindows() ? @"C:\" : "/").Name.Length > 0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Http(int x) =>
        HttpMethod.Get.Method == "GET";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Address(int x) =>
        IPAddress.Loopback.ToString() == "127.0.0.1";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Power(int x) =>
        (int)BigInteger.Pow(x, 2) == x * x;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Encoder(int x) =>
        HtmlEncoder.Default.Encode("<") == "&lt;";

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Json(int x)
    {
        using var json = JsonDocument.Parse("[" + x + "]");
        return json.RootElement[0].GetInt32() == x;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool Pattern(int x) =>
        Regex.IsMatch("A" + x, "^A[89]$");
}
