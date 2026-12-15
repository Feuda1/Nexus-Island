using Nexus.Core;
using Xunit;

namespace Nexus.Tests;

public class BatteryStageFormatterTests
{
    [Theory]
    [InlineData(null, false, false, "")]
    [InlineData(null, true, true, "")]
    [InlineData(50, true, false, "")]
    [InlineData(50, false, false, "")]
    [InlineData(26, false, false, "")]
    [InlineData(98, true, false, "")]
    public void FormatStageSuffix_Unremarkable_IsEmpty(int? pct, bool onAc, bool charging, string expected)
    {
        Assert.Equal(expected, BatteryStageFormatter.FormatStageSuffix(pct, onAc, charging));
    }

    [Theory]
    [InlineData(99, " · полный заряд")]
    [InlineData(100, " · полный заряд")]
    [InlineData(85, " · заряжается")]
    [InlineData(20, " · заряжается")] // charging wins over low: recovering on power
    public void FormatStageSuffix_Charging(int pct, string expected)
    {
        Assert.Equal(expected, BatteryStageFormatter.FormatStageSuffix(pct, onAcPower: true, isCharging: true));
    }

    [Theory]
    [InlineData(99, " · полный заряд")]
    [InlineData(100, " · полный заряд")]
    public void FormatStageSuffix_OnAcFull(int pct, string expected)
    {
        Assert.Equal(expected, BatteryStageFormatter.FormatStageSuffix(pct, onAcPower: true, isCharging: false));
    }

    [Theory]
    [InlineData(10, " · критический заряд")]
    [InlineData(0, " · критический заряд")]
    [InlineData(11, " · низкий заряд")]
    [InlineData(25, " · низкий заряд")]
    public void FormatStageSuffix_DischargingLowAndCritical(int pct, string expected)
    {
        Assert.Equal(expected, BatteryStageFormatter.FormatStageSuffix(pct, onAcPower: false, isCharging: false));
    }

    [Theory]
    [InlineData(5, true, true)]   // weak adapter: Charging flag set, still draining
    [InlineData(8, true, false)]  // on AC but not accepting charge
    [InlineData(10, true, true)]
    public void FormatStageSuffix_CriticalOutranksChargingAndAc(int pct, bool onAc, bool charging)
    {
        Assert.Equal(" · критический заряд", BatteryStageFormatter.FormatStageSuffix(pct, onAc, charging));
    }

    [Theory]
    [InlineData(-5)]
    [InlineData(101)]
    public void FormatStageSuffix_OutOfRangePercent_IsEmpty(int pct)
    {
        Assert.Equal(string.Empty, BatteryStageFormatter.FormatStageSuffix(pct, onAcPower: false, isCharging: false));
    }

    [Fact]
    public void FormatStageSuffix_ChargingFlagWithoutAc_IsNotCharging()
    {
        // Faulty ACPI can set Charging while offline; the card would print
        // "(On battery)" — the suffix must not contradict it with "заряжается".
        Assert.Equal(string.Empty, BatteryStageFormatter.FormatStageSuffix(50, onAcPower: false, isCharging: true));
        Assert.Equal(" · низкий заряд", BatteryStageFormatter.FormatStageSuffix(20, onAcPower: false, isCharging: true));
    }

    [Fact]
    public void FormatStageSuffix_LowOnAc_IsSilent()
    {
        // Low percent while plugged in (just connected) is not a warning.
        Assert.Equal(string.Empty, BatteryStageFormatter.FormatStageSuffix(15, onAcPower: true, isCharging: false));
    }
}
