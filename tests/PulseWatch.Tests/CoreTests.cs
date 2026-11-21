using System;
using System.Collections.Generic;
using System.IO;
using PulseWatch.Core;
using Xunit;

namespace PulseWatch.Tests
{
    public class CoreTests
    {
        [Fact]
        public void FanCurve_EmptyPoints_ReturnsSafeFullSpeed()
        {
            var curve = new FanCurve();
            Assert.Equal(100, curve.Evaluate(45));
        }

        [Fact]
        public void FanCurve_ClampsAndInterpolatesUnorderedPoints()
        {
            var curve = new FanCurve
            {
                Points = new List<CurvePoint>
                {
                    new(80, 100),
                    new(40, 20),
                    new(60, 50)
                }
            };

            Assert.Equal(20, curve.Evaluate(25));
            Assert.Equal(20, curve.Evaluate(40));
            Assert.Equal(35, curve.Evaluate(50), precision: 4);
            Assert.Equal(75, curve.Evaluate(70), precision: 4);
            Assert.Equal(100, curve.Evaluate(80));
            Assert.Equal(100, curve.Evaluate(95));
        }

        [Fact]
        public void FanCurve_DuplicateTemperatures_DoNotProduceNaN()
        {
            var curve = new FanCurve
            {
                Points = new List<CurvePoint>
                {
                    new(50, 30),
                    new(50, 80),
                    new(70, 100)
                }
            };

            double val = curve.Evaluate(50);
            Assert.False(double.IsNaN(val));
            Assert.InRange(val, 30, 80);
        }

        [Fact]
        public void BoardProfile_FindAndScaleVoltage_MatchesX870iAorusProIce()
        {
            Assert.Null(BoardProfile.Find(null));
            Assert.Null(BoardProfile.Find("Unknown Generic Board"));

            var board = BoardProfile.Find("Gigabyte X870I AORUS PRO ICE (rev. 1.0)");
            Assert.NotNull(board);
            Assert.Equal("X870I AORUS PRO ICE", board!.Display);

            // Vcore (index 0): 1:1
            Assert.Equal(1.18f, board.ScaleVoltage(0, 1.18f), precision: 3);
            // +3.3V (index 1): raw * (1 + 6.49 / 10)
            Assert.Equal(3.298f, board.ScaleVoltage(1, 2.0f), precision: 3);
            // +12V (index 2): raw * (1 + 5 / 1)
            Assert.Equal(12.12f, board.ScaleVoltage(2, 2.02f), precision: 3);
            // +5V (index 3): raw * (1 + 1.5 / 1)
            Assert.Equal(5.05f, board.ScaleVoltage(3, 2.02f), precision: 3);
        }

        [Fact]
        public void LianLiTrinity_ParseColor_Handles6Digit8DigitAndInvalidHex()
        {
            Assert.Equal(((byte)0x00, (byte)0xC8, (byte)0xFF), LianLiTrinity.ParseColor("#00C8FF"));
            Assert.Equal(((byte)0x7C, (byte)0x3A, (byte)0xED), LianLiTrinity.ParseColor("#FF7C3AED"));
            Assert.Equal(((byte)0xFF, (byte)0x2D, (byte)0x95), LianLiTrinity.ParseColor("FF2D95"));
            Assert.Equal(((byte)255, (byte)255, (byte)255), LianLiTrinity.ParseColor("not-a-color"));
        }

        [Fact]
        public void SensorHub_LerpColor_ClampsAndInterpolatesStops()
        {
            Assert.Equal("#00C8FF", SensorHub.LerpColor(-0.5));
            Assert.Equal("#00C8FF", SensorHub.LerpColor(0.0));
            Assert.Equal("#FF1E1E", SensorHub.LerpColor(1.0));
            Assert.Equal("#FF1E1E", SensorHub.LerpColor(2.0));

            string mid = SensorHub.LerpColor(0.5);
            Assert.StartsWith("#", mid);
            Assert.Equal(7, mid.Length);
        }

        [Fact]
        public void Defaults_EnsureBaseAndEnsureChannel_CreateProfilesAndDualSourceCaseCurves()
        {
            var cfg = new AppConfig { ActiveProfileId = "missing-profile" };
            Defaults.EnsureBase(cfg);

            Assert.Equal(Defaults.Balanced, cfg.ActiveProfileId);
            Assert.Contains(cfg.Profiles, p => p.Id == Defaults.Silent);
            Assert.Contains(cfg.Profiles, p => p.Id == Defaults.Balanced);
            Assert.Contains(cfg.Profiles, p => p.Id == Defaults.Performance);
            Assert.Contains(cfg.Profiles, p => p.Id == Defaults.Max);

            var caseBalanced = cfg.FindCurve("case-balanced");
            Assert.NotNull(caseBalanced);
            Assert.Contains("@cpu.temp", caseBalanced!.Sources);
            Assert.Contains("@gpu.temp", caseBalanced.Sources);

            Defaults.EnsureChannel(cfg, "aio/pump", ChannelKind.Pump);
            Defaults.EnsureChannel(cfg, "aio/fans", ChannelKind.AioFans);
            Defaults.EnsureChannel(cfg, "gpu0/fan0", ChannelKind.Gpu);
            Defaults.EnsureChannel(cfg, "mb/sys1", ChannelKind.Motherboard);

            var maxProf = cfg.Profiles.Find(p => p.Id == Defaults.Max)!;
            Assert.Equal(FanMode.Fixed, maxProf.Channels["aio/pump"].Mode);
            Assert.Equal(100, maxProf.Channels["aio/pump"].FixedPct);

            var silentProf = cfg.Profiles.Find(p => p.Id == Defaults.Silent)!;
            Assert.Equal(50, silentProf.Channels["aio/pump"].FixedPct);
            Assert.Equal("cpu-silent", silentProf.Channels["aio/fans"].CurveId);
            Assert.Equal("gpu-silent", silentProf.Channels["gpu0/fan0"].CurveId);
            Assert.Equal(FanMode.Auto, silentProf.Channels["mb/sys1"].Mode);
        }

        [Fact]
        public void ConfigStore_LoadFile_MigratesSchemaV1MemoryOffsetAndLeavesV2Intact()
        {
            string tempV1 = Path.Combine(Path.GetTempPath(), $"pw-test-v1-{Guid.NewGuid():N}.json");
            string tempV2 = Path.Combine(Path.GetTempPath(), $"pw-test-v2-{Guid.NewGuid():N}.json");
            try
            {
                File.WriteAllText(tempV1, """
                {
                  "SchemaVersion": 1,
                  "Gpu": {
                    "Applied": { "CoreOffsetMhz": 150, "MemOffsetMhz": 2000 },
                    "Slots": [ { "CoreOffsetMhz": 100, "MemOffsetMhz": 1600 }, null, null, null, null ]
                  }
                }
                """);

                var loadedV1 = ConfigStore.LoadFile(tempV1);
                Assert.Equal(2, loadedV1.SchemaVersion);
                Assert.Equal(1000, loadedV1.Gpu.Applied!.MemOffsetMhz);
                Assert.Equal(800, loadedV1.Gpu.Slots[0]!.MemOffsetMhz);

                File.WriteAllText(tempV2, """
                {
                  "SchemaVersion": 2,
                  "Gpu": {
                    "Applied": { "CoreOffsetMhz": 150, "MemOffsetMhz": 1000 }
                  }
                }
                """);

                var loadedV2 = ConfigStore.LoadFile(tempV2);
                Assert.Equal(2, loadedV2.SchemaVersion);
                Assert.Equal(1000, loadedV2.Gpu.Applied!.MemOffsetMhz);
            }
            finally
            {
                try { File.Delete(tempV1); } catch { }
                try { File.Delete(tempV2); } catch { }
            }
        }

        [Fact]
        public void ConfigStore_ApplyImported_MutatesInPlaceAndClampsBounds()
        {
            var live = new AppConfig();
            Defaults.EnsureBase(live);
            var hubRef = live;

            var imported = new AppConfig
            {
                SchemaVersion = 2,
                PollMs = 50,               // below min (250)
                LianLiExitFanPct = 5,      // below min (30)
                HddPollSeconds = 99999,    // above max (3600)
                NvmePollSeconds = 0,       // below min (1)
                ActiveProfileId = Defaults.Performance,
                Brightness = new Dictionary<string, int> { ["DISPLAY1"] = 75 },
                WebRemote = new WebRemoteConfig { Enabled = true, Port = 5180, Pin = "1234", AllowControl = false }
            };

            ConfigStore.ApplyImported(live, imported);

            Assert.Same(live, hubRef);
            Assert.Equal(250, hubRef.PollMs);
            Assert.Equal(30, hubRef.LianLiExitFanPct);
            Assert.Equal(3600, hubRef.HddPollSeconds);
            Assert.Equal(1, hubRef.NvmePollSeconds);
            Assert.Equal(Defaults.Performance, hubRef.ActiveProfileId);
            Assert.Equal(75, hubRef.Brightness["DISPLAY1"]);
            Assert.True(hubRef.WebRemote.Enabled);
            Assert.False(hubRef.WebRemote.AllowControl);
            Assert.Contains(hubRef.Profiles, p => p.Id == Defaults.Balanced);
        }

        [Fact]
        public void AutomationAndConflicts_HelpersBehaveExpectedly()
        {
            Assert.Equal("Cyberpunk2077", Automation.Strip("Cyberpunk2077.exe"));
            Assert.Equal("DOOM", Automation.Strip("DOOM.EXE"));
            Assert.Equal("eldenring", Automation.Strip("eldenring"));
            Assert.False(Conflicts.WasManuallyRestored("nonexistent-vendor-app"));
        }
    }
}
