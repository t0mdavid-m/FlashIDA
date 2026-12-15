using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using Flash.IDA;
using NUnit.Framework;

namespace Flash.Tests
{
    [TestFixture]
    public class SimulationProtocolTests
    {
        private static void DeleteDirectory(string directory)
        {
            // NTFS/Windows can briefly report "directory not empty" after the
            // consumer has closed its atomically replaced status file.
            // A retry avoids mistaking this cleanup race for a protocol failure.
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    if (Directory.Exists(directory))
                        Directory.Delete(directory, true);
                    return;
                }
                catch (IOException)
                {
                    if (attempt == 19) throw;
                    Thread.Sleep(50);
                }
            }
        }

        private static string NewDirectory()
        {
            string path = Path.Combine(Path.GetTempPath(), "flashida_sim_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            Directory.CreateDirectory(Path.Combine(path, "scans"));
            return path;
        }

        private static string ScanText(int n, int msLevel = 1, string rt = "30.5",
            string cv = "-40")
        {
            return "#FLASHIDA_SIM_V1\t" + n + "\t" + rt + "\t" + msLevel +
                "\t1\t" + cv + "\t" + (100 + n) + "\n" +
                "500.25\t1234.5\n500.75\t456.25\n";
        }

        private static void Publish(string directory, int sequence, string text)
        {
            string file = Path.Combine(directory, "scans", SimulationProtocol.ScanFileName(sequence));
            File.WriteAllText(file + ".tmp", text);
            File.Move(file + ".tmp", file);
        }

        private static void EndProducer(string directory, int count)
        {
            SimulationProtocol.WriteAtomic(Path.Combine(directory, "producer_complete.json"),
                "{\"schema_version\":1,\"scan_count\":" + count + "}");
        }

        private static Dictionary<string, object> State(string directory)
        {
            string path = Path.Combine(directory, "consumer_status.json");
            for (int attempt = 0; attempt < 20; attempt++)
            {
                try
                {
                    // The writer atomically replaces this path. Allow delete sharing on
                    // Windows so the reader cannot block an otherwise valid status update.
                    using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete))
                    using (var reader = new StreamReader(stream))
                    {
                        return new JavaScriptSerializer()
                            .Deserialize<Dictionary<string, object>>(reader.ReadToEnd());
                    }
                }
                catch (IOException)
                {
                    if (attempt == 19) throw;
                    Thread.Sleep(5);
                }
            }
            throw new IOException("Could not read simulation status");
        }

        private static void Until(Func<bool> predicate, string what)
        {
            Assert.IsTrue(SpinWait.SpinUntil(predicate, TimeSpan.FromSeconds(5)), what);
        }

        [Test, Category("Tier1")]
        public void Codec_PreservesNativeNumberRtFaimsAndPeaksUnderGermanCulture()
        {
            string directory = NewDirectory();
            CultureInfo saved = Thread.CurrentThread.CurrentCulture;
            try
            {
                Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
                Publish(directory, 1, ScanText(1));
                var scan = SimulationProtocol.ReadScan(
                    Path.Combine(directory, "scans", SimulationProtocol.ScanFileName(1)));
                Assert.AreEqual(1, scan.Sequence);
                Assert.AreEqual(101, scan.InstrumentScanNumber);
                Assert.AreEqual(30.5 / 60.0, scan.RetentionTimeMinutes, 1e-12);
                Assert.AreEqual(-40.0, scan.FaimsCv);
                Assert.IsTrue(scan.FaimsEnabled);
                CollectionAssert.AreEqual(new[] { 500.25, 500.75 }, scan.Mzs);
                CollectionAssert.AreEqual(new[] { 1234.5, 456.25 }, scan.Intensities);
            }
            finally
            {
                Thread.CurrentThread.CurrentCulture = saved;
                DeleteDirectory(directory);
            }
        }

        [Test, Category("Tier1")]
        public void Codec_RetriesTemporaryWindowsFileShareViolation()
        {
            string directory = NewDirectory();
            Task lockTask = null;
            var acquired = new ManualResetEventSlim(false);
            try
            {
                string file = Path.Combine(directory, "scans", SimulationProtocol.ScanFileName(1));
                File.WriteAllText(file, ScanText(1));
                lockTask = Task.Run(() =>
                {
                    using (var held = new FileStream(file, FileMode.Open,
                        FileAccess.ReadWrite, FileShare.None))
                    {
                        acquired.Set();
                        Thread.Sleep(300);
                    }
                });
                Assert.IsTrue(acquired.Wait(TimeSpan.FromSeconds(5)), "Test lock was not acquired");
                var timer = Stopwatch.StartNew();
                var scan = SimulationProtocol.ReadScan(file);
                Assert.AreEqual(1, scan.Sequence);
                Assert.GreaterOrEqual(timer.ElapsedMilliseconds, 200,
                    "Reader should wait for the temporary writer lock to clear");
                Assert.IsTrue(lockTask.Wait(TimeSpan.FromSeconds(5)), "Lock task did not complete");
            }
            finally
            {
                if (lockTask != null) lockTask.Wait(TimeSpan.FromSeconds(5));
                acquired.Dispose();
                DeleteDirectory(directory);
            }
        }

        [Test, Category("Tier1")]
        public void Codec_RejectsNonFiniteAndInvalidPayloads()
        {
            string directory = NewDirectory();
            try
            {
                foreach (string bad in new[]
                {
                    ScanText(1, rt: "NaN"),
                    ScanText(1, rt: "-1"),
                    ScanText(1).Replace("500.25", "Infinity"),
                    ScanText(1).Replace("1234.5", "-10"),
                    ScanText(1).Replace("\t1\t-40\t", "\t0\t-40\t")
                })
                {
                    string file = Path.Combine(directory, "bad.scan");
                    File.WriteAllText(file, bad);
                    Assert.Throws<FormatException>(() => SimulationProtocol.ReadScan(file));
                }
            }
            finally { DeleteDirectory(directory); }
        }

        [Test, Category("Tier1")]
        public void Consumer_ReportsBusyAndQueuedAndOnlyAcknowledgesAfterProcessing()
        {
            string directory = NewDirectory();
            var entered = new ManualResetEventSlim(false);
            var release = new ManualResetEventSlim(false);
            Task run = null;
            try
            {
                var consumer = new SimulationDirectoryConsumer(directory,
                    new BlockingProcessor(entered, release), pollMilliseconds: 5, inputTimeoutSeconds: 5);
                run = Task.Run(() => consumer.Run());

                Until(() => File.Exists(Path.Combine(directory, "consumer_status.json")), "ready status missing");
                Publish(directory, 1, ScanText(1));
                Until(() => entered.IsSet, "first scan did not enter the worker");
                Assert.AreEqual(0, Convert.ToInt32(State(directory)["last_completed_sequence"]));
                Assert.AreEqual(1, Convert.ToInt32(State(directory)["processing_scans"]));
                Assert.AreEqual(false, State(directory)["idle"]);

                Publish(directory, 2, ScanText(2, rt: "30.7"));
                Until(() => Convert.ToInt32(State(directory)["queued_scans"]) == 1, "backlog not counted");
                Assert.AreEqual(0, Convert.ToInt32(State(directory)["last_completed_sequence"]));

                EndProducer(directory, 2);
                release.Set();
                Assert.IsTrue(run.Wait(TimeSpan.FromSeconds(5)), "consumer did not finish");
                Assert.IsFalse(run.IsFaulted, "" + run.Exception);
                var final = State(directory);
                Assert.AreEqual("complete", final["state"]);
                Assert.AreEqual(2, Convert.ToInt32(final["last_completed_sequence"]));
                Assert.AreEqual(0, Convert.ToInt32(final["queued_scans"]));
                Assert.AreEqual(0, Convert.ToInt32(final["processing_scans"]));
            }
            finally
            {
                release.Set();
                if (run != null)
                {
                    try { run.Wait(TimeSpan.FromSeconds(10)); }
                    catch (AggregateException) { /* failure already surfaced by test */ }
                }
                DeleteDirectory(directory);
            }
        }

        [Test, Category("Tier1")]
        public void Consumer_RejectsProducerCompletionWithMissingScan()
        {
            string directory = NewDirectory();
            try
            {
                var consumer = new SimulationDirectoryConsumer(directory, new NoOpProcessor(),
                    pollMilliseconds: 5, inputTimeoutSeconds: 5);
                EndProducer(directory, 1);
                Assert.Throws<IOException>(() => consumer.Run());
                Assert.AreEqual("failed", State(directory)["state"]);
            }
            finally { DeleteDirectory(directory); }
        }

        [Test, Category("Tier1")]
        public void Processor_EchoesOnlyEngineMintedSurveyIdAndLogsUnfulfilledMs2()
        {
            var engine = new FakeEngine();
            engine.Commands.Enqueue(new ScanCommand
            {
                MsnLevel = 1, IsAgc = 0, Priority = 3, FaimsEnabled = 1,
                FaimsCv = -40.0, ScanDescription = "!!#S"
            });
            engine.Commands.Enqueue(new ScanCommand
            {
                MsnLevel = 2, Priority = 1, ScanDescription = "!!$2",
                FaimsEnabled = 1, FaimsCv = -40.0
            });
            engine.Commands.Enqueue(new ScanCommand
            {
                MsnLevel = 1, IsAgc = 0, Priority = 3, FaimsEnabled = 1,
                FaimsCv = -40.0, ScanDescription = "!!%S"
            });
            using (var log = new StringWriter())
            {
                var processor = new SimulatedAcquisitionProcessor(engine, log);
                var sample = LoadSample(ScanText(1));
                processor.Process(sample);
                Assert.AreEqual(1, engine.ProcessCount);
                Assert.AreEqual("!!#S", engine.LastDescription);
                StringAssert.Contains("unfulfilled", log.ToString());
                StringAssert.Contains("!!$2", log.ToString());
                StringAssert.Contains("survey_echo", log.ToString());
            }
        }

        [Test, Category("Tier1")]
        public void Processor_RejectsFaimsMismatchAndUnrelatedMs2()
        {
            var engine = new FakeEngine();
            engine.Commands.Enqueue(new ScanCommand
            {
                MsnLevel = 1, Priority = 3, FaimsEnabled = 1,
                FaimsCv = -50.0, ScanDescription = "!!#S"
            });
            using (var log = new StringWriter())
            {
                var processor = new SimulatedAcquisitionProcessor(engine, log);
                Assert.Throws<InvalidOperationException>(() => processor.Process(LoadSample(ScanText(1))));
                Assert.Throws<NotSupportedException>(() =>
                    processor.Process(LoadSample(ScanText(1, msLevel: 2))));
                Assert.AreEqual(0, engine.ProcessCount);
            }
        }

        [Test, Category("Tier1")]
        public void Consumer_JoinsWorkerOnIngestionFailure()
        {
            string directory = NewDirectory();
            using (var entered = new ManualResetEventSlim(false))
            using (var release = new ManualResetEventSlim(false))
            {
                Task run = null;
                try
                {
                    var consumer = new SimulationDirectoryConsumer(directory,
                        new BlockingProcessor(entered, release), 5, 10);
                    Publish(directory, 1, ScanText(1));
                    run = Task.Run(() => consumer.Run());
                    Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
                    Publish(directory, 2, ScanText(3));
                    Until(() => (string)State(directory)["state"] == "failed", "failure not published");
                    Assert.IsFalse(run.IsCompleted, "consumer returned while worker was active");
                    release.Set();
                    Assert.Throws<AggregateException>(() => run.Wait());
                    Assert.IsInstanceOf<FormatException>(run.Exception.GetBaseException());
                    Assert.AreEqual("failed", State(directory)["state"]);
                    Assert.AreEqual(1, Convert.ToInt32(State(directory)["last_completed_sequence"]));
                }
                finally
                {
                    release.Set();
                    if (run != null)
                    {
                        try { run.Wait(); }
                        catch (AggregateException) { }
                    }
                    DeleteDirectory(directory);
                }
            }
        }

        [Test, Category("Tier1")]
        public void Consumer_DoesNotAcknowledgeFailedProcessing()
        {
            string directory = NewDirectory();
            try
            {
                Publish(directory, 1, ScanText(1));
                EndProducer(directory, 1);
                var consumer = new SimulationDirectoryConsumer(directory, new FailingProcessor(), 5, 5);
                Assert.Throws<InvalidOperationException>(() => consumer.Run());
                Assert.AreEqual("failed", State(directory)["state"]);
                Assert.AreEqual(0, Convert.ToInt32(State(directory)["last_completed_sequence"]));
            }
            finally { DeleteDirectory(directory); }
        }

        private class FailingProcessor : ISimulatedScanProcessor
        {
            public void Process(SimulatedSpectrum spectrum)
            {
                throw new InvalidOperationException("test processing failure");
            }
        }

        [Test, Category("Tier1")]
        public void Processor_AcknowledgesAgcWithoutInventingMs2()
        {
            var engine = new FakeEngine();
            engine.Commands.Enqueue(new ScanCommand { MsnLevel = 1, IsAgc = 1,
                FaimsCv = -40, ScanDescription = "!!AS" });
            engine.Commands.Enqueue(new ScanCommand { MsnLevel = 1, FaimsEnabled = 1,
                FaimsCv = -40, ScanDescription = "!!BS" });
            engine.Commands.Enqueue(new ScanCommand { MsnLevel = 1, FaimsEnabled = 1,
                FaimsCv = -40, ScanDescription = "!!CS" });
            using (var log = new StringWriter())
            {
                new SimulatedAcquisitionProcessor(engine, log).Process(LoadSample(ScanText(1)));
                Assert.AreEqual(1, engine.AgcCount);
                Assert.AreEqual(1, engine.ProcessCount);
                Assert.AreEqual("!!BS", engine.LastDescription);
                StringAssert.Contains("agc_empty_ack", log.ToString());
            }
        }

        [Test, Category("Tier1")]
        public void Processor_RejectsUnboundedCommandDrain()
        {
            var engine = new FakeEngine();
            for (int i = 0; i < 4096; i++)
                engine.Commands.Enqueue(new ScanCommand { MsnLevel = 2, ScanDescription = "!!A2" });
            using (var log = new StringWriter())
            {
                Assert.Throws<IOException>(() =>
                    new SimulatedAcquisitionProcessor(engine, log).Process(LoadSample(ScanText(1))));
                Assert.AreEqual(0, engine.ProcessCount);
                Assert.AreEqual(0, engine.Commands.Count);
            }
        }

        [TestCase("{\"schema_version\":true,\"scan_count\":1}")]
        [TestCase("{\"schema_version\":\"1\",\"scan_count\":1}")]
        [TestCase("{\"schema_version\":1,\"scan_count\":true}")]
        [TestCase("{\"schema_version\":1,\"scan_count\":\"1\"}")]
        [TestCase("{\"schema_version\":1,\"scan_count\":1.5}")]
        [TestCase("{\"schema_version\":1,\"scan_count\":null}")]
        [TestCase("{\"schema_version\":1,\"scan_count\":-1}")]
        [TestCase("null")]
        public void Codec_RejectsInvalidCompletionMarker(string json)
        {
            string file = Path.GetTempFileName();
            try
            {
                File.WriteAllText(file, json);
                Assert.Throws<FormatException>(() => SimulationProtocol.ReadProducerCount(file));
            }
            finally { File.Delete(file); }
        }

        [Test, Category("Tier1")]
        public void Consumer_StatusCannotBeClaimedTwice()
        {
            string directory = NewDirectory();
            try
            {
                int owners = 0;
                int rejected = 0;
                Parallel.Invoke(
                    () => ClaimStatus(directory, ref owners, ref rejected),
                    () => ClaimStatus(directory, ref owners, ref rejected));
                Assert.AreEqual(1, owners);
                Assert.AreEqual(1, rejected);
                Assert.AreEqual("ready", State(directory)["state"]);
            }
            finally { DeleteDirectory(directory); }
        }

        private static void ClaimStatus(string directory, ref int owners, ref int rejected)
        {
            try
            {
                new SimulationStatus(directory);
                Interlocked.Increment(ref owners);
            }
            catch (IOException) { Interlocked.Increment(ref rejected); }
        }

        [TestCase("single")]
        [TestCase("missing")]
        [TestCase("multiplex")]
        [TestCase("ms3")]
        [TestCase("german")]
        [TestCase("disabled")]
        [TestCase("bounded")]
        public void Processor_ExportsStageZeroDiagnostics(string scenario)
        {
            var saved = Thread.CurrentThread.CurrentCulture;
            try
            {
                if (scenario == "german")
                    Thread.CurrentThread.CurrentCulture = new CultureInfo("de-DE");
                int enabled = scenario == "disabled" ? 0 : 1;
                double cv = enabled == 0 ? 0 : -40;
                var survey = new ScanCommand { MsnLevel = 1, Priority = 3,
                    FaimsEnabled = enabled, FaimsCv = cv, ScanDescription = "!!AS" };
                var command = new ScanCommand { MsnLevel = 2, Priority = 1,
                    FaimsEnabled = enabled, FaimsCv = cv, ScanDescription = "!!B2",
                    MonoMass = 12000.25, NumStages = 1,
                    Stages = new[] { new IsolationStage { PrecursorMz = 1001.5, ChargeState = 12 } } };
                string mass = "12000.25", charge = "12", mz = "1001.5", extraMzs = "", extraCharges = "";
                if (scenario == "missing")
                {
                    command.MonoMass = Double.PositiveInfinity;
                    command.Stages[0] = new IsolationStage { PrecursorMz = Double.NaN };
                    mass = charge = mz = "";
                }
                if (scenario == "multiplex" || scenario == "ms3" || scenario == "bounded")
                {
                    command.Notches = new Notch[18];
                    command.Notches[0] = new Notch { PrecursorMz = 1091.5, ChargeState = 11 };
                    command.Notches[1] = new Notch { PrecursorMz = 1201.5, ChargeState = 10 };
                    command.Notches[9] = new Notch { PrecursorMz = 333, ChargeState = 3 };
                    command.Stage0NotchCount = 2;
                    command.Stage1NotchCount = 1;
                    extraMzs = "1091.5,1201.5";
                    extraCharges = "11,10";
                    if (scenario == "ms3")
                    {
                        command.MsnLevel = 3;
                        command.NumStages = 2;
                        command.MonoMassS1 = 999;
                        command.Stages = new[] { command.Stages[0],
                            new IsolationStage { PrecursorMz = 333, ChargeState = 3 } };
                    }
                    if (scenario == "bounded")
                    {
                        command.Stage0NotchCount = 100;
                        extraMzs += new string(',', 7);
                        extraCharges += new string(',', 7);
                    }
                }
                var engine = new FakeEngine();
                engine.Commands.Enqueue(survey);
                engine.Commands.Enqueue(command);
                engine.Commands.Enqueue(survey);
                string input = ScanText(1);
                if (enabled == 0) input = input.Replace("\t1\t-40\t", "\t0\t0\t");
                using (var log = new StringWriter())
                {
                    new SimulatedAcquisitionProcessor(engine, log).Process(LoadSample(input));
                    var lines = log.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                    Assert.AreEqual(3, lines.Length);
                    CollectionAssert.AreEqual(new[] { "sequence", "rt_seconds", "tracking_id",
                        "ms_level", "priority", "disposition", "precursor_mz", "faims_cv",
                        "mono_mass", "charge", "faims_enabled", "additional_precursor_mzs",
                        "additional_charges" }, lines[0].Split('\t'));
                    var surveyFields = lines[1].Split('\t');
                    Assert.AreEqual(13, surveyFields.Length);
                    CollectionAssert.AreEqual(new[] { "", "", enabled.ToString(CultureInfo.InvariantCulture), "", "" },
                        new[] { surveyFields[8], surveyFields[9], surveyFields[10], surveyFields[11], surveyFields[12] });
                    Assert.AreEqual("", surveyFields[6]);
                    var fields = lines[2].Split('\t');
                    Assert.AreEqual(13, fields.Length);
                    Assert.AreEqual("!!B2", fields[2]);
                    Assert.AreEqual("unfulfilled", fields[5]);
                    Assert.AreEqual(mz, fields[6]);
                    CollectionAssert.AreEqual(new[] { mass, charge, enabled.ToString(CultureInfo.InvariantCulture), extraMzs, extraCharges },
                        new[] { fields[8], fields[9], fields[10], fields[11], fields[12] });
                    Assert.AreEqual(1, engine.ProcessCount);
                }
            }
            finally { Thread.CurrentThread.CurrentCulture = saved; }
        }

        private static SimulatedSpectrum LoadSample(string input)
        {
            string file = Path.GetTempFileName();
            try
            {
                File.WriteAllText(file, input);
                return SimulationProtocol.ReadScan(file);
            }
            finally { File.Delete(file); }
        }

        private class BlockingProcessor : ISimulatedScanProcessor
        {
            private readonly ManualResetEventSlim entered;
            private readonly ManualResetEventSlim release;
            public BlockingProcessor(ManualResetEventSlim entered, ManualResetEventSlim release)
            {
                this.entered = entered;
                this.release = release;
            }
            public void Process(SimulatedSpectrum spectrum)
            {
                if (spectrum.Sequence == 1)
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5)))
                        throw new TimeoutException("test processor timed out");
                }
            }
        }

        private class NoOpProcessor : ISimulatedScanProcessor
        {
            public void Process(SimulatedSpectrum spectrum) { }
        }

        private class FakeEngine : ISimulationEngine
        {
            public readonly Queue<ScanCommand> Commands = new Queue<ScanCommand>();
            public int ProcessCount;
            public int AgcCount;
            public string LastDescription;

            public int GetNextScanCommand(ref ScanCommand command)
            {
                if (Commands.Count == 0) throw new Exception("unexpected engine drain");
                command = Commands.Dequeue();
                return 1;
            }
            public int ProcessScan(SimulatedSpectrum scan, string engineDescription)
            {
                ProcessCount++;
                LastDescription = engineDescription;
                return 0;
            }
            public int AcknowledgeAgc(string desc, double rt, double cv) { AgcCount++; return 0; }
        }
    }
}
