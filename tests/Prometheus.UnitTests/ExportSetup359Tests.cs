using System;
using System.Collections.Generic;
using System.IO;
using Prometheus.Client.Services;
using Prometheus.Core.Storage;
using Xunit;

namespace Prometheus.UnitTests;

public sealed class ExportSetup359Tests
{
    [Fact]
    public void CustomRangeAndLastFrameAreIndependentOfMontageMarks()
    {
        var sequence = ProjectStore.CreateNew().ActiveSequence!;
        sequence.MarkInSeconds = .5;
        sequence.MarkOutSeconds = 3;
        var custom = new ExportTimeRange(1.25, 2.25);
        Assert.Equal(custom, ExportTimeRange.Resolve(sequence, true, custom));
        Assert.Equal(new ExportTimeRange(.5, 3), ExportTimeRange.Resolve(sequence, true));
        Assert.Equal(.5, sequence.MarkInSeconds);
        Assert.Equal(3, sequence.MarkOutSeconds);
        Assert.Equal(2.25 - 1d / 30, custom.FrameAt(2.25, 30), 9);
        Assert.Throws<ArgumentException>(() => custom.FrameAt(1, 30));
    }

    [Fact]
    public void CompletionActionsUseThePublishedFileAndCleanupChecksTheProject()
    {
        var file = Path.GetTempFileName();
        try
        {
            var opened = new List<string>();
            var flags = new ExportFollowUp(Reveal: true, Play: true, ReviewCleanup: true);
            var missing = ExportFollowUpActions.Run(file, flags, true, opened.Add, opened.Add);
            Assert.Equal("output_missing", missing.Cleanup);
            Assert.Empty(opened);

            File.WriteAllText(file, "synthetic artifact");
            var result = ExportFollowUpActions.Run(file, flags, false, opened.Add, opened.Add);
            Assert.Equal(new[] { file, file }, opened);
            Assert.Equal("opened", result.Reveal);
            Assert.Equal("opened", result.Play);
            Assert.Equal("project_required", result.Cleanup);

            var isolatedFailure = ExportFollowUpActions.Run(file, flags, true,
                _ => throw new IOException("Explorer"), opened.Add);
            Assert.Equal("failed", isolatedFailure.Reveal);
            Assert.Equal("opened", isolatedFailure.Play);
            Assert.Equal("ready", isolatedFailure.Cleanup);
        }
        finally { File.Delete(file); }
    }
}
