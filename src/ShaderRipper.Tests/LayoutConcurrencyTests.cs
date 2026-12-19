using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using ShaderRipper.Resolve;

namespace ShaderRipper.Tests;

[TestFixture, NonParallelizable]
public class LayoutConcurrencyTests
{
    [Test]
    public void ResolversSeeACompleteTableDuringReload()
    {
        string previous = TmpLayouts.ResolvedDir;
        bool enabled = TmpLayouts.Enabled;
        string file = Path.GetTempFileName();
        try
        {
            TmpLayouts.Enabled = true;
            File.WriteAllText(file, """
                {"layouts":[{"rows":4,"bytes":64,"members":[
                    {"type":"float4","name":"A","offset":0},
                    {"type":"float4","name":"B","offset":16},
                    {"type":"float4","name":"C","offset":32},
                    {"type":"float4","name":"D","offset":48}
                ]}]}
                """);
            Assert.That(TmpLayouts.Load(file), Is.EqualTo(1));
            using var start = new Barrier(4);
            var workers = new Task[4];
            for (int i = 0; i < workers.Length; i++)
            {
                bool writer = i == 0;
                workers[i] = Task.Factory.StartNew(() =>
                {
                    if (!start.SignalAndWait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                    if (writer)
                    {
                        for (int j = 0; j < 128; j++)
                            if (TmpLayouts.Load(file) != 1) throw new InvalidDataException("Reload failed.");
                        return;
                    }
                    for (int j = 0; j < 512; j++)
                    {
                        var map = TmpLayouts.Match(4, ["A", "B", "C", "D"], [0, 3], out _);
                        if (map?.Count != 4 || map[(3, 0)].expr != new CbPath("D"))
                            throw new InvalidDataException("Reader observed an incomplete layout.");
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            }
            Task.WaitAll(workers);
        }
        finally
        {
            TmpLayouts.Load(previous);
            TmpLayouts.Enabled = enabled;
            File.Delete(file);
        }
    }
}
