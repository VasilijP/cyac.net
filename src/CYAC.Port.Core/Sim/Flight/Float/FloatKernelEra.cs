using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CYAC.Port.Core.Sim.Flight.Float;

/// <summary>
/// The float kernels' era stamp for an input log that carries a ClassicFloat or FreeFloat segment.  The kernel era
/// is per SEGMENT, and every switch event opens a new segment.  The stamp names BOTH float flavours; a segment's era
/// follows from its kernel (<see cref="EraOf"/>).  The integer <see cref="FlightKernelEra"/> stays exactly as it
/// is — the integer kernel runs every step in all three modes — and this record is written beside it ONLY when the
/// log has a float segment, so a classic log's JSON is byte-identical to that of a log written before the float
/// kernels existed.
/// </summary>
/// <param name="Era">
/// The <see cref="ActiveKernel.ClassicFloat"/> (same-dynamics) era, <see cref="ClassicFloatV1"/>: the integer law's own step
/// increments (<see cref="FloatKernelLabOptions.SameDynamics"/>), boundary states the integer's.
/// </param>
/// <param name="FreeEra">The <see cref="ActiveKernel.FreeFloat"/> era, <see cref="FreeFloatV1"/>: the continuous laws.</param>
/// <param name="SubStepTicks">The FreeFloat sub-step, PIT ticks (<see cref="FlightKernelDriver.SubStepTicks"/>).</param>
/// <param name="Trig">
/// The trig <see cref="ClassicFloatV1"/> uses: the fixed-point tables (<c>TrigTables</c>, <c>image@0x14D9C</c>) — so a
/// ClassicFloat segment replays exactly on every platform.
/// </param>
/// <param name="FreeTrig">
/// The trig <see cref="FreeFloatV1"/> uses: <c>System.Math</c>, a platform C-runtime call in .NET — so a FreeFloat
/// segment's replay exactness is per-platform.
/// </param>
/// <param name="FieldSetHash">A hash of the DUAL registry (<see cref="FlightFieldRegistry.Dual"/>): what the transforms carry.</param>
public readonly record struct FloatKernelEra(
    string Era,
    string FreeEra,
    int SubStepTicks,
    string Trig,
    string FreeTrig,
    string FieldSetHash)
{
    /// <summary>The same-dynamics float era (the <c>classic.float</c> engine).</summary>
    public const string ClassicFloatV1 = "classic_float_v1";

    /// <summary>The continuous float era (the <c>free-float</c> engine).</summary>
    public const string FreeFloatV1 = "free_float_v1";

    /// <summary>The trig of <see cref="ClassicFloatV1"/>.</summary>
    public const string TableTrig = "TrigTables";

    /// <summary>The trig of <see cref="FreeFloatV1"/>.</summary>
    public const string SystemMathTrig = "System.Math";

    /// <summary>This build's float eras.</summary>
    public static FloatKernelEra Current { get; } = new(
        ClassicFloatV1, FreeFloatV1, FlightKernelDriver.SubStepTicks, TableTrig, SystemMathTrig, ComputeFieldSetHash());

    /// <summary>The era a segment flown in <paramref name="kernel"/> belongs to.</summary>
    /// <param name="kernel">The segment's kernel.</param>
    /// <returns><see cref="KernelEra.DetV1"/> (Classic), <see cref="Era"/> or <see cref="FreeEra"/>.</returns>
    public string EraOf(ActiveKernel kernel) => kernel switch
    {
        ActiveKernel.ClassicFloat => Era,
        ActiveKernel.FreeFloat => FreeEra,
        _ => KernelEra.DetV1,
    };

    private static string ComputeFieldSetHash()
    {
        StringBuilder manifest = new StringBuilder();
        foreach (FlightFieldInfo field in FlightFieldRegistry.Dual)
        {
            manifest.Append(string.Create(
                CultureInfo.InvariantCulture,
                $"{field.Home} +0x{field.Offset:X3}:{field.IntegerType} {field.CodecName}\n"));
        }

        byte[] digest = SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToString()));
        return "0x" + Convert.ToHexString(digest, 0, 8).ToLowerInvariant();
    }
}
