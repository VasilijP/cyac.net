using CYAC.Port.Core.Data;

namespace CYAC.Port.Host.Settings;

/// <summary>The live state a row's <see cref="PortSetting.Annotate"/> and <see cref="PortSetting.Offered"/> read.</summary>
/// <param name="Rasterizer">The attached rasterizer.</param>
/// <param name="Tree">The data tree, or null when the store was not given one.</param>
public sealed record SettingContext(FlightRasterizer Rasterizer, DataTree? Tree);
