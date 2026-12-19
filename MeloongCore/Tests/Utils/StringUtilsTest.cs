namespace MeloongCore.Tests;
public class StringUtilsTests : TestBase {

    #region 速度格式化

    [Test]
    public async Task 速度_零字节_显示0KB每秒() {
        await Assert.That(StringUtils.FormatSpeed(0L)).IsEqualTo("0 KB/s");
    }

    [Test]
    public async Task 速度_低于1KB_仍然以KB为单位() {
        string text = StringUtils.FormatSpeed(512L);
        await Assert.That(text.EndsWith("KB/s")).IsTrue();
        await Assert.That(text.StartsWith("0")).IsTrue();
    }

    [Test]
    public async Task 速度_接近1MB_不会显示成1000KB每秒() {
        // 回归点：999.6 KB/s 会被四舍五入成 1000，
        // 旧实现按「原始值 < 1000」判档，于是显示「1000 KB/s」这种不合规读数。
        string text = StringUtils.FormatSpeed(1_023_590L);
        await Assert.That(text.Contains("1000")).IsFalse();
        await Assert.That(text.EndsWith("MB/s")).IsTrue();
    }

    [Test]
    public async Task 速度_典型档位_单位与数值正确() {
        await Assert.That(StringUtils.FormatSpeed(128L * 1024L)).IsEqualTo("128 KB/s");
        await Assert.That(StringUtils.FormatSpeed(5L * 1024L * 1024L)).IsEqualTo("5 MB/s");
        await Assert.That(StringUtils.FormatSpeed(2L * 1024L * 1024L * 1024L)).IsEqualTo("2 GB/s");
    }

    [Test]
    public async Task 速度_负数_按零处理() {
        await Assert.That(StringUtils.FormatSpeed(-12345L)).IsEqualTo("0 KB/s");
    }

    #endregion

}
