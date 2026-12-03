using FlowLedger.Infrastructure.Windows.Monitoring;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FlowLedger.Windows.Tests;

[TestClass]
public sealed class ProcessImagePathTests
{
    [TestMethod]
    public void MissingImagePathRemainsMissing()
    {
        Assert.IsNull(ProcessImagePath.Normalize(null));
        Assert.IsNull(ProcessImagePath.Normalize(""));
        Assert.IsNull(ProcessImagePath.Normalize("   "));
    }

    [TestMethod]
    public void NormalizesSeparatorsAndDosPathPrefix()
    {
        Assert.AreEqual(@"C:\Tools\sample.exe", ProcessImagePath.Normalize(@"\??\C:/Tools/sample.exe"));
    }

    [TestMethod]
    public void MapsHarddiskDeviceToDriveLetter()
    {
        var path = ProcessImagePath.Normalize(@"\Device\HarddiskVolume3\Users\test\sample.exe",
            device => device == @"\Device\HarddiskVolume3" ? "C:" : null);

        Assert.AreEqual(@"C:\Users\test\sample.exe", path);
    }

    [TestMethod]
    public void UnmappedDevicePathIsPreservedRatherThanGuessed()
    {
        const string path = @"\Device\HarddiskVolume9\Tools\sample.exe";
        Assert.AreEqual(path, ProcessImagePath.Normalize(path, _ => null));
    }
}
