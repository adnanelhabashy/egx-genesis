using EgxGenesis.Modules.Records;

namespace EgxGenesis.Api.Tests.Attachments;

public sealed class FakeAttachmentScannerTests
{
    // The scan worker polls, so it may start the held scan before or after the test releases it.
    [Fact]
    public async Task Release_reaches_a_scan_that_already_started()
    {
        var scanner = new FakeAttachmentScanner();
        scanner.HoldNextScan();
        var scan = scanner.ScanAsync(Stream.Null, CancellationToken.None);
        Assert.False(scan.IsCompleted);

        scanner.Release(AttachmentScanVerdict.Clean);

        Assert.Equal(AttachmentScanVerdict.Clean, await scan.WaitAsync(TimeSpan.FromSeconds(5)));
    }
}
