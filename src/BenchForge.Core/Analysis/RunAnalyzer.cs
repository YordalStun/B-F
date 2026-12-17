using BenchForge.Core.Model;
using BenchForge.Core.Platform;

namespace BenchForge.Core.Analysis;

/// <summary>Looks through one finished (or crashed) run and produces findings + recommended fixes.</summary>
public static class RunAnalyzer
{
    public static void Analyze(RunResult r)
    {
        var f = new List<Finding>();
        bool laptop = r.Plan.Settings.LaptopRules;
        if (laptop) LaptopTemperatures(r, f); else Temperatures(r, f);
        Cooling(r, f, laptop);
        if (laptop) LaptopClocks(r, f); else Throttling(r, f);
        PowerAndBattery(r, f);
        Errors(r, f);
        Memory(r, f);
        Performance(r, f);
        Power(r, f);
        StabilityTests(r, f);
        PeripheralChecks(r.Hardware, f);
        NetworkDuringRun(r, f);
        FramePacing(r, f);
        GpuTransferAndApis(r, f);
        r.Findings = f.OrderByDescending(x => x.Severity).ToList();
        r.Recommendations = RecommendationEngine.Build(r);
    }

    private static double? Max(RunResult r, string key) => r.KeyStats.TryGetValue(key, out var s) ? s.Max : null;
    private static double? Avg(RunResult r, string key) => r.KeyStats.TryGetValue(key, out var s) ? s.Avg : null;

    /// <summary>Laptops are designed to sit at the thermal limit; judge sustained performance instead of temperature.</summary>
    private static void LaptopTemperatures(RunResult r, List<Finding> f)
    {
        if (Max(r, KeyMetrics.CpuTemp) is double ct)
        {
            double atLimit = ShareAtOrAbove(r, KeyMetrics.CpuTemp, 94);
            if (ct >= 105) f.Add(new Finding { Severity = Severity.Critical, Component = Component.Cpu, Title = $"CPU went above its maximum ({ct:0} °C)", Detail = "Even laptops should not exceed ~100–105 °C. The cooling system may be blocked or failing." });
            else if (ct >= 94) f.Add(new Finding { Severity = Severity.Info, Component = Component.Cpu, Title = $"CPU ran at its thermal limit ({ct:0} °C, {atLimit:P0} of the time) — normal for laptops", Detail = "Laptop CPUs are designed to run at their limit and slow down just enough to stay there. What matters is how much performance they keep — see the cooling result." });
            else f.Add(new Finding { Severity = Severity.Info, Component = Component.Cpu, Title = $"CPU temperature OK (max {ct:0} °C)" });
        }
        if (Max(r, KeyMetrics.GpuTemp) is double gt)
        {
            if (gt >= 95) f.Add(new Finding { Severity = Severity.Warning, Component = Component.Gpu, Title = $"GPU very hot ({gt:0} °C)", Detail = "Above what most laptop GPUs allow. Check vents and fans for dust." });
            else if (gt >= 85) f.Add(new Finding { Severity = Severity.Info, Component = Component.Gpu, Title = $"GPU at its laptop limit ({gt:0} °C) — normal under full load" });
            else f.Add(new Finding { Severity = Severity.Info, Component = Component.Gpu, Title = $"GPU temperature OK (max {gt:0} °C)" });
        }
        if (Max(r, KeyMetrics.GpuHotspot) is double hs && hs >= 110)
            f.Add(new Finding { Severity = Severity.Warning, Component = Component.Gpu, Title = $"GPU hot spot very high ({hs:0} °C)", Detail = "Could mean worn thermal paste or a blocked heatsink." });
        if (Max(r, KeyMetrics.DiskTemp) is double dt && dt >= 75)
            f.Add(new Finding { Severity = Severity.Warning, Component = Component.Storage, Title = $"Drive runs hot ({dt:0} °C)", Detail = "Laptop NVMe drives throttle when hot; heavy writes will slow down." });
        if (Max(r, KeyMetrics.CpuTemp) is double c2 && c2 > 80 && r.KeyStats.TryGetValue(KeyMetrics.CpuFan, out var fan) && fan.Max < 100)
            f.Add(new Finding { Severity = Severity.Critical, Component = Component.Cpu, Title = "Fan not detected spinning", Detail = $"CPU reached {c2:0} °C while the fan reported {fan.Max:0} RPM. Check the fan works (listen for it under load)." });
    }

    /// <summary>On laptops only a drop below the CPU's base clock under load is a real problem.</summary>
    private static void LaptopClocks(RunResult r, List<Finding> f)
    {
        int baseClock = r.Hardware?.Cpu.MaxClockMHz ?? 0;
        if (baseClock <= 0) return;
        var clock = r.Timeline.Series(KeyMetrics.ChannelId(KeyMetrics.CpuClock)).ToList();
        foreach (var step in r.Steps.Where(s => s.Kind == StepKind.Stress && s.Components.Contains(Component.Cpu) && s.End != null))
        {
            double t0 = (step.Start - r.StartTime).TotalSeconds + 30, t1 = (step.End!.Value - r.StartTime).TotalSeconds;
            var win = clock.Where(p => p.T >= t0 && p.T <= t1).Select(p => p.V).ToList();
            if (win.Count < 10) continue;
            double avg = win.Average();
            if (avg < baseClock * 0.8)
            {
                f.Add(new Finding { Severity = Severity.Warning, Component = Component.Cpu, Title = $"CPU fell below its base clock under load ({avg:0} MHz vs {baseClock} MHz base)", Detail = "Running below base speed means the laptop is throttling hard — heat, a weak/unoriginal charger, or a quiet/battery-saver power mode." });
                break;
            }
        }
    }

    /// <summary>
    /// Cooling result: how much of its early peak performance the CPU keeps during a sustained stress step
    /// (uses BenchForge's own throughput measurement, so it works even without temperature sensors).
    /// </summary>
    private static void Cooling(RunResult r, List<Finding> f, bool laptop)
    {
        var series = r.Timeline.Series("test/cpu.stress").ToList();
        if (series.Count < 30) return;
        double? best = null;
        foreach (var step in r.Steps.Where(s => s.Kind == StepKind.Stress && s.Components.Contains(Component.Cpu) && s.End != null))
        {
            double start = (step.Start - r.StartTime).TotalSeconds, end = (step.End!.Value - r.StartTime).TotalSeconds;
            if (end - start < 60) continue;
            var win = series.Where(p => p.T >= start + 3 && p.T <= end - 1).ToList();
            if (win.Count < 30) continue;
            var early = win.Where(p => p.T <= start + 18).Select(p => p.V).ToList();
            var late = win.Skip((int)(win.Count * 0.7)).Select(p => p.V).ToList();
            if (early.Count < 5 || late.Count < 5) continue;
            double ratio = SustainedRatio(early, late);
            best = best == null ? ratio : Math.Min(best.Value, ratio);
            var module = step.Modules.FirstOrDefault(m => m.Component == Component.Cpu);
            module?.SubScores.Add(new SubScore { Name = "Sustained performance (cooling)", Group = "Stress", Value = Math.Round(ratio * 100, 1), Unit = "% of peak" });
        }
        if (best is not double b) return;
        var (sev, verdict, detail) = CoolingVerdict(b, laptop);
        f.Add(new Finding
        {
            Severity = sev, Component = Component.Cpu,
            Title = $"Cooling: {verdict} — CPU keeps {b:P0} of its peak performance under sustained load",
            Detail = detail,
        });
    }

    public static double SustainedRatio(IReadOnlyList<double> early, IReadOnlyList<double> late)
    {
        // Peak = average of the best half of the early samples (ignores ramp-up noise).
        double peak = early.OrderByDescending(x => x).Take(Math.Max(1, early.Count / 2)).Average();
        return peak <= 0 ? 0 : Math.Min(1.05, late.Average() / peak);
    }

    public static (Severity Severity, string Verdict, string Detail) CoolingVerdict(double ratio, bool laptop) => ratio switch
    {
        >= 0.90 => (Severity.Info, "Excellent", "Performance barely drops when hot — the cooling keeps up."),
        >= 0.80 => (Severity.Info, laptop ? "Good (typical laptop)" : "Good", laptop ? "A small drop is normal for laptops as they settle at their power/temperature limit." : "A small drop as the PC heats up."),
        >= 0.65 => (Severity.Warning, "Weak — cooling is struggling", "The CPU loses a noticeable amount of speed once hot. Cleaning dust, better airflow or a performance power mode usually helps."),
        _ => (Severity.Critical, "Poor — heavy thermal throttling", "The CPU loses a lot of speed under sustained load. The cooling system is likely clogged, the fan weak, or the thermal paste dried out."),
    };

    private static double ShareAtOrAbove(RunResult r, string key, double limit)
    {
        var s = r.Timeline.Series(KeyMetrics.ChannelId(key)).Select(p => p.V).ToList();
        return s.Count == 0 ? 0 : s.Count(v => v >= limit) / (double)s.Count;
    }

    private static void PowerAndBattery(RunResult r, List<Finding> f)
    {
        var ac = r.Timeline.Series(KeyMetrics.ChannelId(KeyMetrics.OnAc)).ToList();
        if (ac.Count > 0)
        {
            int off = ac.Count(p => p.V < 0.5);
            if (off == ac.Count)
                f.Add(new Finding { Severity = Severity.Warning, Title = "The whole test ran on battery", Detail = "On battery the PC is power-limited — scores and stress results are lower than with the charger plugged in." });
            else if (off > 0)
            {
                var first = ac.First(p => p.V < 0.5);
                f.Add(new Finding { Severity = Severity.Warning, Title = $"Charger was disconnected {TimeFormat.Short(TimeSpan.FromSeconds(first.T))} into the test", Detail = "Results after that point are power-limited. If you didn't unplug it, check the charger, cable and laptop power socket." });
            }
        }
        if (r.Hardware is { BatteryWearPercent: double wear } && wear >= 30)
            f.Add(new Finding
            {
                Severity = wear >= 50 ? Severity.Warning : Severity.Info,
                Title = $"Battery holds only {100 - wear:0}% of its original charge",
                Detail = $"Design {r.Hardware.BatteryDesignCapacityWh:0.#} Wh, now {r.Hardware.BatteryFullChargeWh:0.#} Wh." + (wear >= 50 ? " A worn battery can also cause sudden shut-offs under heavy load." : ""),
            });
    }

    private static void Temperatures(RunResult r, List<Finding> f)
    {
        if (Max(r, KeyMetrics.CpuTemp) is double ct)
        {
            if (ct >= 95) f.Add(new Finding { Severity = Severity.Critical, Component = Component.Cpu, Title = $"CPU overheating ({ct:0} °C)", Detail = "The CPU hit its thermal limit. It will throttle hard and long-term stability suffers." });
            else if (ct >= 85) f.Add(new Finding { Severity = Severity.Warning, Component = Component.Cpu, Title = $"CPU runs hot ({ct:0} °C)", Detail = "Under full load the CPU got close to its limit. Better cooling would give more headroom." });
            else f.Add(new Finding { Severity = Severity.Info, Component = Component.Cpu, Title = $"CPU temperature OK (max {ct:0} °C)" });
        }
        if (Max(r, KeyMetrics.GpuTemp) is double gt)
        {
            if (gt >= 88) f.Add(new Finding { Severity = Severity.Warning, Component = Component.Gpu, Title = $"GPU runs hot ({gt:0} °C)", Detail = "The graphics card is near its throttle point. Check case airflow, fan curve and dust." });
            else f.Add(new Finding { Severity = Severity.Info, Component = Component.Gpu, Title = $"GPU temperature OK (max {gt:0} °C)" });
        }
        if (Max(r, KeyMetrics.GpuHotspot) is double hs && hs >= 105)
            f.Add(new Finding { Severity = Severity.Critical, Component = Component.Gpu, Title = $"GPU hot spot very high ({hs:0} °C)", Detail = "A large gap between core and hot-spot temperature often means dried-out thermal paste or poor cooler contact." });
        if (Max(r, KeyMetrics.GpuMemTemp) is double mt && mt >= 100)
            f.Add(new Finding { Severity = Severity.Warning, Component = Component.Gpu, Title = $"GPU memory very hot ({mt:0} °C)", Detail = "VRAM above 100 °C can cause artifacts and crashes. Thermal pads may need replacing." });
        if (Max(r, KeyMetrics.DiskTemp) is double dt && dt >= 70)
            f.Add(new Finding { Severity = Severity.Warning, Component = Component.Storage, Title = $"Drive runs hot ({dt:0} °C)", Detail = "NVMe drives throttle around 70-80 °C. A heatsink or airflow over the drive helps." });
        if (Max(r, KeyMetrics.CpuTemp) is double c2 && c2 > 75 && r.KeyStats.TryGetValue(KeyMetrics.CpuFan, out var fan) && fan.Max < 100)
            f.Add(new Finding { Severity = Severity.Critical, Component = Component.Cpu, Title = "CPU fan not detected spinning", Detail = $"CPU reached {c2:0} °C while the CPU fan header reported {fan.Max:0} RPM. Check the fan is connected to CPU_FAN and spinning (pumps may use AIO_PUMP)." });
    }

    /// <summary>Clock drop between the start and end of each stress step while hot = thermal throttling.</summary>
    private static void Throttling(RunResult r, List<Finding> f)
    {
        foreach (var (comp, clockKey, tempKey, hotLimit) in new[] { (Component.Cpu, KeyMetrics.CpuClock, KeyMetrics.CpuTemp, 85.0), (Component.Gpu, KeyMetrics.GpuClock, KeyMetrics.GpuTemp, 80.0) })
        {
            var clock = r.Timeline.Series(KeyMetrics.ChannelId(clockKey)).ToList();
            var temp = r.Timeline.Series(KeyMetrics.ChannelId(tempKey)).ToList();
            if (clock.Count < 20) continue;
            foreach (var step in r.Steps.Where(s => s.Kind == StepKind.Stress && s.Components.Contains(comp) && s.End != null))
            {
                double t0 = (step.Start - r.StartTime).TotalSeconds + 10, t1 = (step.End!.Value - r.StartTime).TotalSeconds - 2;
                var win = clock.Where(p => p.T >= t0 && p.T <= t1).ToList();
                if (win.Count < 12) continue;
                int q = Math.Max(3, win.Count / 5);
                double early = win.Take(q).Average(p => p.V), late = win.Skip(win.Count - q).Average(p => p.V);
                double drop = 1 - late / Math.Max(1, early);
                double maxTemp = temp.Where(p => p.T >= t0 && p.T <= t1).Select(p => p.V).DefaultIfEmpty(0).Max();
                if (drop >= 0.08 && early > 500)
                {
                    bool thermal = maxTemp >= hotLimit;
                    f.Add(new Finding
                    {
                        Severity = thermal ? Severity.Warning : Severity.Info, Component = comp,
                        Title = $"{comp.Display()} {(thermal ? "thermal throttling" : "clock drop")} during \"{step.Name}\"",
                        Detail = $"Clock fell from {early:0} MHz to {late:0} MHz ({drop:P0}) while temperature peaked at {maxTemp:0} °C." +
                                 (thermal ? " The part is slowing itself down to stay cool." : " Probably a power limit rather than heat."),
                    });
                    break;
                }
            }
        }
        // Throughput fall-off reported by the CPU stress itself.
        foreach (var m in r.AllModules.Where(m => m.Component == Component.Cpu && m.Kind == StepKind.Stress))
        {
            var drop = m.SubScores.FirstOrDefault(s => s.Name == "Throughput drop over test");
            if (drop != null && drop.Value >= 10 && !f.Any(x => x.Component == Component.Cpu && (x.Title.Contains("throttl") || x.Title.StartsWith("Cooling:"))))
                f.Add(new Finding { Severity = Severity.Warning, Component = Component.Cpu, Title = $"CPU performance dropped {drop.Value:0}% during the stress test", Detail = "Sustained performance fell over time — typically heat or power limits (throttling)." });
        }
    }

    /// <summary>Windows out of memory (before or during the run), and a PC that hasn't been restarted for a long time.</summary>
    private static void Memory(RunResult r, List<Finding> f)
    {
        var starved = r.AllModules.Where(MemoryShortage.Is).ToList();
        bool starvedErrors = r.Errors.Any(e => MemoryShortage.Is(e.Message));
        var snap = r.MemoryAtStart ?? r.Hardware?.Memory;
        var low = MemoryShortage.Problem(snap);
        if (starved.Count > 0 || starvedErrors)
        {
            var tests = string.Join(", ", starved.Select(m => $"{m.Component.Display()} {(m.Kind == StepKind.Benchmark ? "benchmark" : "stress")}").Distinct());
            f.Add(new Finding
            {
                Severity = Severity.Critical, Title = "Windows ran out of memory during the test",
                Detail = $"{(tests.Length > 0 ? tests + " could not run" : "A test could not start")} because Windows had no memory left to give (RAM + page file full). " +
                         "This is not a hardware error — results from this run don't say anything about the RAM. " + (low != null ? "At the start: " + low + " " : "") +
                         "Usually a program or driver is holding a lot of memory, or the PC hasn't been restarted in a long time. " + MemoryShortage.Advice(snap),
            });
        }
        else if (low != null)
            f.Add(new Finding
            {
                Severity = Severity.Warning, Title = "Windows is almost out of memory",
                Detail = low + " Tests may fail to start and results can be lower than normal. " + MemoryShortage.Advice(snap),
            });

        if (r.Hardware?.LastBoot is DateTime boot && (DateTime.Now - boot).TotalDays >= 14)
        {
            int days = (int)(DateTime.Now - boot).TotalDays;
            f.Add(new Finding
            {
                Severity = days >= 60 || starved.Count > 0 || low != null ? Severity.Warning : Severity.Info,
                Title = $"PC has not restarted in {days} days",
                Detail = "Programs and drivers that slowly leak memory build up over time." +
                         (r.Hardware.FastStartupEnabled == true ? " Fast Startup is on, so 'Shut down' does not reset Windows — only Start › Restart does." : "") +
                         " Restart before testing so results reflect the hardware.",
            });
        }
    }

    private static void Errors(RunResult r, List<Finding> f)
    {
        foreach (var g in r.AllModules.Where(m => m.ErrorCount > 0 || (m.Failed && !MemoryShortage.Is(m))).GroupBy(m => m.Component))
        {
            int errors = g.Sum(m => m.ErrorCount);
            var info = string.Join(" ", g.SelectMany(m => m.Info).Where(kv => kv.Key.StartsWith("Errors") || kv.Key.StartsWith("Failing") || kv.Key == "Data integrity").Select(kv => $"{kv.Key}: {kv.Value}."));
            var failed = g.FirstOrDefault(m => m.Failed && m.FailureReason != "Cancelled" && !MemoryShortage.Is(m));
            switch (g.Key)
            {
                case Component.Cpu when errors > 0:
                    f.Add(new Finding { Severity = Severity.Critical, Component = Component.Cpu, Title = $"CPU produced {errors} wrong results", Detail = "A healthy CPU never miscalculates. This means the CPU is unstable (overclock, undervolt, too little voltage, overheating) or faulty. " + info });
                    break;
                case Component.Memory when errors > 0:
                    f.Add(new Finding { Severity = Severity.Critical, Component = Component.Memory, Title = $"RAM errors found ({errors})", Detail = "Data written to RAM came back different. Causes: unstable XMP/EXPO profile, a faulty stick, or poor seating. " + info });
                    break;
                case Component.Storage when errors > 0:
                    f.Add(new Finding { Severity = Severity.Critical, Component = Component.Storage, Title = "Drive returned corrupted data", Detail = "Data read back from the drive did not match what was written. Back up important files now. " + info });
                    break;
                case Component.Gpu when failed != null && Gpu.GpuModule.IsWindowFailure(failed.FailureReason):
                    f.Add(new Finding { Severity = Severity.Warning, Component = Component.Gpu, Title = "3D test could not open a window",
                        Detail = "This is a setup problem, not a graphics-card fault: the GPU was never loaded. It usually happens over remote desktop / screen share, " +
                                 "or when antivirus blocks the test. Run the test at the PC itself, or pick DirectX 11/12 or Vulkan (they can run without a window). " + failed.FailureReason });
                    break;
                case Component.Gpu when failed != null:
                    f.Add(new Finding { Severity = Severity.Critical, Component = Component.Gpu, Title = "3D test crashed / stopped responding", Detail = failed.FailureReason ?? "" });
                    break;
                case Component.Gpu when errors > 0:
                    f.Add(new Finding { Severity = Severity.Critical, Component = Component.Gpu, Title = $"Video memory errors ({errors})", Detail = "The GPU returned wrong data from its memory — unstable memory overclock, overheating VRAM or a failing card. " + info });
                    break;
                default:
                    if (failed != null) f.Add(new Finding { Severity = Severity.Warning, Component = g.Key, Title = $"{g.Key.Display()} test did not complete", Detail = failed.FailureReason ?? "" });
                    break;
            }
        }
        if (r.AbortReason != null && !r.AbortReason.StartsWith("Stopped by user"))
            f.Add(new Finding { Severity = Severity.Critical, Title = "Run stopped early", Detail = r.AbortReason });
        if (r.Crash != null)
            f.Add(new Finding { Severity = Severity.Critical, Component = r.Crash.SuspectedComponent, Title = r.Crash.Summary, Detail = string.Join(" ", r.Crash.Explanation) });
    }

    private static void Performance(RunResult r, List<Finding> f)
    {
        var hw = r.Hardware;
        var mem = r.AllModules.FirstOrDefault(m => m.Component == Component.Memory && m.Kind == StepKind.Benchmark && !m.Failed);
        if (mem != null && hw != null)
        {
            double read = mem.SubScores.FirstOrDefault(s => s.Name == "Read bandwidth")?.Value ?? 0;
            int sticks = hw.MemoryModules.Count;
            int speed = hw.MemoryModules.Select(m => m.ConfiguredSpeedMTs).DefaultIfEmpty(0).Max();
            if (speed > 0 && read > 0)
            {
                // Theoretical dual-channel bandwidth = speed × 8 bytes × 2 channels.
                double dual = speed * 8.0 * 2;
                double efficiency = read / dual;
                if (sticks == 1 || efficiency < 0.42)
                    f.Add(new Finding { Severity = Severity.Warning, Component = Component.Memory, Title = "RAM may be running in single-channel mode", Detail = $"Read bandwidth {read:0} MB/s is only {efficiency:P0} of what dual-channel {speed} MT/s should give ({sticks} module{(sticks == 1 ? "" : "s")} detected).", Confidence = sticks == 1 ? 0.9 : 0.5 });
            }
        }
        if (hw != null)
        {
            var slow = hw.MemoryModules.Where(m => m.SpeedMTs > 0 && m.ConfiguredSpeedMTs > 0 && m.ConfiguredSpeedMTs < m.SpeedMTs * 0.9).ToList();
            if (slow.Count > 0)
                f.Add(new Finding { Severity = Severity.Info, Component = Component.Memory, Title = $"RAM running at {slow[0].ConfiguredSpeedMTs} MT/s (rated {slow[0].SpeedMTs} MT/s)", Detail = "The memory profile (XMP/EXPO) is not enabled in the BIOS — free performance is available." });
        }
        foreach (var disk in r.AllModules.Where(m => m.Component == Component.Storage && m.Kind == StepKind.Benchmark && !m.Failed))
        {
            double seq = disk.SubScores.FirstOrDefault(s => s.Name.StartsWith("Sequential read"))?.Value ?? 0;
            var target = disk.Info.GetValueOrDefault("Target", "");
            var drive = hw?.Disks.FirstOrDefault(d => d.Volumes.Any(v => target.StartsWith(v, StringComparison.OrdinalIgnoreCase)));
            if (drive == null || seq <= 0) continue;
            var link = drive.BusType.Contains("NVMe", StringComparison.OrdinalIgnoreCase) ? hw!.PcieLinks.FirstOrDefault(l => l.Kind == "NVMe") : null;
            var (expected, kind) = Storage.SmartParser.Expected(drive, link);
            if (expected <= 0) continue;
            if (seq < expected * 0.6)
                f.Add(new Finding
                {
                    Severity = Severity.Warning, Component = Component.Storage,
                    Title = $"{drive.Model} is slower than a {kind} should be ({seq:0} MB/s, expected {expected:0}+)",
                    Detail = drive.MediaType == "HDD" ? "Hard drives slow down when fragmented or failing; check health." :
                             drive.BusType.Contains("NVMe", StringComparison.OrdinalIgnoreCase)
                                 ? "Check the M.2 slot (CPU-connected slot, PCIe generation in BIOS), drive temperature/throttling and free space."
                                 : "Check the SATA cable and port (use SATA 6 Gb/s), AHCI mode and free space.",
                });
            else
                f.Add(new Finding { Severity = Severity.Info, Component = Component.Storage, Title = $"{drive.Model}: speed as expected for a {kind} ({seq:0} MB/s)" });
        }
        foreach (var m in r.AllModules.Where(m => m.Component == Component.Storage))
        {
            foreach (var st in m.SubScores.Where(s => s.Name.Contains("stalls over 50 ms") && s.Value > 0))
                f.Add(new Finding { Severity = st.Value >= 5 ? Severity.Warning : Severity.Info, Component = Component.Storage, Title = $"Drive stalled {st.Value:0}× for over 50 ms ({st.Name.Split(' ')[0].ToLowerInvariant()}s)", Detail = "Short freezes while the PC waits for the drive. Common with failing drives, overheating NVMe, DRAM-less SSDs that are nearly full, or loose cables." });
            var bad = m.SubScores.FirstOrDefault(s => s.Name.StartsWith("Unreadable areas"));
            if (bad is { Value: > 0 }) f.Add(new Finding { Severity = Severity.Critical, Component = Component.Storage, Title = $"Surface scan found {bad.Value:0} unreadable areas (bad sectors)", Detail = "Data in those areas can't be read. Back up now and replace the drive. " + m.Info.GetValueOrDefault("Unreadable areas at (GB)", "") });
            var slowAreas = m.SubScores.FirstOrDefault(s => s.Name.StartsWith("Slow areas"));
            if (slowAreas is { Value: > 0 }) f.Add(new Finding { Severity = Severity.Warning, Component = Component.Storage, Title = $"Surface scan found {slowAreas.Value:0} very slow areas (over 500 ms per read)", Detail = "Weak areas the drive struggles to read — often the first sign of a failing hard drive or worn SSD." });
            var cache = m.SubScores.FirstOrDefault(s => s.Name == "Fast write cache (SLC) size");
            var after = m.SubScores.FirstOrDefault(s => s.Name == "Write speed after cache is full");
            if (cache != null && after != null)
                f.Add(new Finding
                {
                    Severity = Severity.Info, Component = Component.Storage,
                    Title = $"Fast write cache runs out after ~{cache.Value:0.#} GB, then {after.Value:0} MB/s",
                    Detail = after.Value < 200 ? "Large copies (games, videos) will slow down a lot once the cache is full — typical of QLC / budget SSDs. Normal behaviour, not a fault." : "Normal SSD behaviour; speed after the cache is still decent.",
                });
        }
        DriveHealthFindings(hw, f);
        var gpu = r.AllModules.FirstOrDefault(m => m.Component == Component.Gpu && m.Info.TryGetValue("Renderer", out var rend) && (rend.Contains("llvmpipe", StringComparison.OrdinalIgnoreCase) || rend.Contains("lavapipe", StringComparison.OrdinalIgnoreCase) || rend.Contains("Microsoft Basic", StringComparison.OrdinalIgnoreCase) || rend.Contains("SwiftShader", StringComparison.OrdinalIgnoreCase) || rend.Contains("GDI Generic", StringComparison.OrdinalIgnoreCase)));
        if (gpu != null)
            f.Add(new Finding { Severity = Severity.Critical, Component = Component.Gpu, Title = "3D test ran on a software renderer", Detail = $"Renderer was '{gpu.Info["Renderer"]}', not your graphics card. The GPU driver is missing or broken — install the latest driver from NVIDIA/AMD/Intel." });
        var intel = r.AllModules.FirstOrDefault(m => m.Component == Component.Gpu && m.Info.TryGetValue("Renderer", out var rend) && rend.Contains("Intel", StringComparison.OrdinalIgnoreCase));
        if (intel != null && hw != null && hw.Gpus.Count > 1 && hw.Gpus.Any(g => !g.Name.Contains("Intel", StringComparison.OrdinalIgnoreCase)))
            f.Add(new Finding { Severity = Severity.Warning, Component = Component.Gpu, Title = "3D test ran on the integrated GPU", Detail = "A dedicated graphics card is installed but the test used Intel graphics. On laptops, set BenchForge to 'High performance' in Windows Settings › Display › Graphics; on desktops plug the monitor into the graphics card." });
    }

    /// <summary>Findings that come from drive health data alone (SMART, NVMe log, PCIe link, TRIM, alignment).</summary>
    private static void DriveHealthFindings(HardwareInventory? hw, List<Finding> f)
    {
        if (hw == null) return;
        foreach (var d in hw.Disks)
        {
            long Raw(int id) => d.Smart.FirstOrDefault(a => a.Id == id)?.Raw ?? 0;
            long realloc = Raw(5), pending = Raw(197), uncorrectable = Raw(198), crc = Raw(199);
            if (realloc + pending + uncorrectable > 0)
                f.Add(new Finding { Severity = Severity.Critical, Component = Component.Storage, Title = $"{d.Model}: SMART shows damaged sectors", Detail = $"Reallocated {realloc}, pending {pending}, uncorrectable {uncorrectable}. The drive is wearing out or failing — back up now." });
            foreach (var a in d.Smart.Where(a => a.Failing))
                f.Add(new Finding { Severity = Severity.Critical, Component = Component.Storage, Title = $"{d.Model}: SMART attribute '{a.Name}' has failed its threshold", Detail = $"Value {a.Current}, threshold {a.Threshold}." });
            if (crc > 0)
                f.Add(new Finding { Severity = Severity.Warning, Component = Component.Storage, Title = $"{d.Model}: {crc} interface CRC errors", Detail = "Data got corrupted on the way between drive and PC — almost always a bad or loose SATA cable or port, not the drive itself." });
            if (d.Nvme is NvmeHealthInfo n)
            {
                if (n.CriticalWarning != 0)
                    f.Add(new Finding { Severity = Severity.Critical, Component = Component.Storage, Title = $"{d.Model}: NVMe critical warning", Detail = Storage.SmartParser.DescribeCriticalWarning(n.CriticalWarning) + ". Back up now." });
                if (n.SpareThresholdPercent > 0 && n.AvailableSparePercent <= n.SpareThresholdPercent)
                    f.Add(new Finding { Severity = Severity.Critical, Component = Component.Storage, Title = $"{d.Model}: spare space used up ({n.AvailableSparePercent}%)", Detail = "The SSD has run out of spare blocks to replace worn ones." });
                if (n.PercentageUsed >= 100)
                    f.Add(new Finding { Severity = Severity.Critical, Component = Component.Storage, Title = $"{d.Model}: past its rated lifetime ({n.PercentageUsed}% used)", Detail = $"{n.DataWrittenTB:0.#} TB written. Plan a replacement and keep backups." });
                else if (n.PercentageUsed >= 80)
                    f.Add(new Finding { Severity = Severity.Warning, Component = Component.Storage, Title = $"{d.Model}: {n.PercentageUsed}% of rated lifetime used", Detail = $"{n.DataWrittenTB:0.#} TB written." });
                if (n.MediaErrors > 0)
                    f.Add(new Finding { Severity = Severity.Warning, Component = Component.Storage, Title = $"{d.Model}: {n.MediaErrors} media errors", Detail = "The SSD has hit uncorrectable data errors. Back up important data and watch the count." });
                if (n.UnsafeShutdowns > 50 && n.PowerCycles > 0 && n.UnsafeShutdowns > n.PowerCycles * 0.2)
                    f.Add(new Finding { Severity = Severity.Info, Component = Component.Storage, Title = $"{d.Model}: {n.UnsafeShutdowns} unsafe shutdowns", Detail = "Many power losses / hard resets — matches crash or power problems if you have them." });
            }
            if (d.Misaligned == true && d.MediaType == "SSD")
            {
                var which = d.MisalignedPartitions.Count > 0 ? " — " + string.Join("; ", d.MisalignedPartitions) + "." : "";
                var letter = d.MisalignedPartitions.Select(p => p.Split(' ')[0]).FirstOrDefault(p => p.EndsWith(':'));
                f.Add(new Finding
                {
                    Severity = Severity.Warning, Component = Component.Storage,
                    Title = $"{d.Model}: partition {(letter != null ? letter + " " : "")}not aligned to 4 KB",
                    Detail = $"SSDs write in 4 KB pages; a partition that starts between pages makes every small write touch two pages — slower and more wear{which} Usually caused by cloning an old hard drive.",
                });
            }
        }
        foreach (var l in hw.PcieLinks.Where(l => l.Degraded))
            f.Add(new Finding
            {
                // GPUs drop their link to save power at idle, so a low reading taken at idle is only informational.
                Severity = l.Kind == "GPU" ? Severity.Info : Severity.Warning, Component = l.Kind == "GPU" ? Component.Gpu : Component.Storage,
                Title = $"{l.Device} is running at PCIe {l.CurrentGen}.0 ×{l.CurrentWidth} (supports {l.MaxGen}.0 ×{l.MaxWidth})",
                Detail = l.Kind == "GPU"
                    ? "Graphics cards drop link speed when idle — this only matters if it stays low under load. Otherwise check the card is in the top x16 slot, the riser cable, and the PCIe setting in BIOS."
                    : "The SSD is limited by its slot: use an M.2 slot wired to the CPU, check the BIOS PCIe setting, and that the slot isn't sharing lanes with SATA ports.",
            });
        if (hw.TrimEnabled == false && hw.Disks.Any(d => d.MediaType == "SSD"))
            f.Add(new Finding { Severity = Severity.Warning, Component = Component.Storage, Title = "TRIM is turned off", Detail = "Without TRIM, SSDs slow down over time and wear faster." });
    }

    /// <summary>Monitors, network adapters and USB ports (inventory only, no test needed).</summary>
    private static void PeripheralChecks(HardwareInventory? hw, List<Finding> f)
    {
        if (hw == null) return;
        foreach (var d in hw.Displays)
        {
            if (d.MaxHzAtCurrentResolution > d.CurrentHz + 5 && d.CurrentHz > 0)
                f.Add(new Finding
                {
                    Severity = Severity.Warning, Title = $"{d.Name} runs at {d.CurrentHz} Hz but supports {d.MaxHzAtCurrentResolution} Hz",
                    Detail = $"At {d.Width}×{d.Height}. Games and the desktop will look less smooth than they should. Set it in Windows Settings › System › Display › Advanced display › Choose a refresh rate.",
                });
            else if (d.MaxHz > d.CurrentHz + 5 && d.MaxHz >= 100 && d.CurrentHz > 0)
                f.Add(new Finding
                {
                    Severity = Severity.Info, Title = $"{d.Name} can do {d.MaxHz} Hz at a lower resolution",
                    Detail = $"It runs at {d.Width}×{d.Height} @ {d.CurrentHz} Hz. If you expected a higher refresh at full resolution, the cable or port may be limiting it (use DisplayPort or an HDMI 2.1 cable).",
                });
            if (d.MaxWidth > 0 && (d.Width < d.MaxWidth || d.Height < d.MaxHeight) && d.Width > 0)
                f.Add(new Finding { Severity = Severity.Info, Title = $"{d.Name} is not at its full resolution", Detail = $"Running {d.Width}×{d.Height}; it supports {d.MaxWidth}×{d.MaxHeight}. Text and images will be less sharp." });
        }
        foreach (var n in hw.NetworkAdapters.Where(n => n.Connected))
        {
            if (n.Kind == "Wired" && n.LinkMbps is double mbps && mbps > 0 && mbps <= 100)
                f.Add(new Finding
                {
                    Severity = Severity.Warning, Title = $"Network cable link is only {mbps:0} Mbit/s ({n.Name})",
                    Detail = "Almost every wired port today is 1,000 Mbit/s or faster. 100 Mbit/s usually means a damaged cable (one wire pair broken), a loose plug, or an old switch/router port.",
                });
            if (n.Kind == "Wi-Fi" && n.WifiSignalPercent is int sig && sig < 50)
                f.Add(new Finding { Severity = Severity.Info, Title = $"Weak Wi-Fi signal ({sig}%)", Detail = $"{n.Name}{(n.WifiBand != null ? $" on {n.WifiBand}" : "")}. Expect slower, less stable internet; move closer to the router or use 5 GHz / a cable." });
        }
        foreach (var u in hw.UsbDevices.Where(u => u.Degraded))
            f.Add(new Finding
            {
                Severity = Severity.Warning, Title = $"{u.Name} is a USB 3 device running at {u.Speed} speed",
                Detail = "It could be up to 10× faster. Plug it into a USB 3 port (usually blue, or marked SS), use a USB 3 cable, avoid unpowered hubs and front-panel ports with old internal cables, and update the chipset / USB drivers.",
            });
    }

    private static void NetworkDuringRun(RunResult r, List<Finding> f)
    {
        foreach (var t in r.Network.Where(t => t.Sent >= 20))
        {
            if (t.Dropouts > 0)
                f.Add(new Finding
                {
                    Severity = Severity.Warning, Title = $"Network dropped out {t.Dropouts}× during the test ({t.Name.ToLowerInvariant()})",
                    Detail = $"No reply for {NetworkMonitor.DropoutPings * 2}+ seconds. Lost {t.LossPercent:0.#}% of pings overall. Network adapters that drop under heavy load usually need a driver update or 'Allow the computer to turn off this device to save power' turned off.",
                });
            else if (t.LossPercent >= 2)
                f.Add(new Finding { Severity = Severity.Warning, Title = $"{t.LossPercent:0.#}% of network pings lost during the test ({t.Name.ToLowerInvariant()})", Detail = $"Average {t.AvgMs:0} ms, worst {t.MaxMs:0} ms." });
            else if (t.Name == "Router" && t.MaxMs > 200)
                f.Add(new Finding { Severity = Severity.Info, Title = $"Ping to the router spiked to {t.MaxMs:0} ms during the test", Detail = $"Average {t.AvgMs:0} ms. Spikes under load point to Wi-Fi interference or the network driver being starved of CPU time." });
        }
    }

    /// <summary>PCIe copy speed to the graphics card vs what its link should manage; and big gaps between graphics APIs.</summary>
    private static void GpuTransferAndApis(RunResult r, List<Finding> f)
    {
        foreach (var m in r.AllModules.Where(m => m.Component == Component.Gpu))
        {
            var up = m.SubScores.FirstOrDefault(s => s.Name.StartsWith("PCIe upload"));
            var link = r.Hardware?.PcieLinks.FirstOrDefault(l => l.Kind == "GPU");
            if (up != null && link != null && link.MaxGen > 0)
            {
                double expected = Scoring.ScoreReferences.PcieGBs(link.MaxGen, link.MaxWidth);
                if (expected > 0 && up.Value < expected * 0.5)
                    f.Add(new Finding
                    {
                        Severity = Severity.Warning, Component = Component.Gpu, Title = $"Graphics card transfers only {up.Value:0.0} GB/s over PCIe",
                        Detail = $"Its slot supports PCIe {link.MaxGen}.0 ×{link.MaxWidth} (about {expected:0.0} GB/s). Under load the link was {link}. Check the card is in the top x16 slot, any riser cable, and the PCIe setting in BIOS.",
                    });
            }
            var apiScores = m.SubScores.Where(s => s.Group == "Graphics APIs" && s.Value > 0).ToList();
            if (apiScores.Count > 1)
            {
                var best = apiScores.MaxBy(s => s.Value)!; var worst = apiScores.MinBy(s => s.Value)!;
                if (worst.Value < best.Value * 0.5)
                    f.Add(new Finding
                    {
                        Severity = Severity.Warning, Component = Component.Gpu, Title = $"{worst.Name.Replace(" score", "")} is far slower than {best.Name.Replace(" score", "")}",
                        Detail = $"{worst.Value:0} vs {best.Value:0} points on the same scenes. A big gap usually means an old or broken driver for that API — reinstall the latest graphics driver (clean install).",
                    });
            }
        }
    }

    /// <summary>Stutter: 1% lows far below the average frame rate.</summary>
    private static void FramePacing(RunResult r, List<Finding> f)
    {
        foreach (var m in r.AllModules.Where(m => m.Component == Component.Gpu && m.Kind == StepKind.Benchmark))
        {
            var bad = m.SubScores.Where(s => s.Detail != null && s.Value > 30 && s.Low1Fps is double low && low < s.Value * 0.4).ToList();
            if (bad.Count > 0)
                f.Add(new Finding
                {
                    Severity = Severity.Warning, Component = Component.Gpu, Title = "Stutter in the 3D test",
                    Detail = string.Join("; ", bad.Select(s => $"{s.Name}: {s.Value:0} FPS average but 1% lows of {s.Low1Fps:0} FPS")) + ". Usually background programs, a CPU or drive holding the game back, power-saving, or driver issues.",
                });
        }
    }

    /// <summary>Core cycler, light-load and load-spike results.</summary>
    private static void StabilityTests(RunResult r, List<Finding> f)
    {
        foreach (var step in r.Steps)
        {
            var cpu = step.Modules.FirstOrDefault(m => m.Component == Component.Cpu);
            if (cpu == null) continue;
            switch (step.Variant)
            {
                case StepVariants.CoreCycle:
                {
                    var bad = cpu.SubScores.Where(s => s.Group == "Per core" && s.Detail != null).Select(s => s.Name).ToList();
                    if (bad.Count > 0)
                        f.Add(new Finding
                        {
                            Severity = Severity.Critical, Component = Component.Cpu,
                            Title = $"{string.Join(", ", bad)} made calculation errors at single-core boost",
                            Detail = "These cores fail when running alone at their highest clock — the classic sign of a too-aggressive undervolt / Curve Optimizer value, or a weak core. " + (cpu.Info.TryGetValue("Errors by core", out var e) ? e : ""),
                        });
                    else if (cpu.SubScores.Any(s => s.Group == "Per core"))
                        f.Add(new Finding { Severity = Severity.Info, Component = Component.Cpu, Title = "Every core passed the core cycler", Detail = cpu.Info.GetValueOrDefault("Time per core", "") + " per core at single-core boost, no errors." });
                    var perCore = cpu.SubScores.Where(s => s.Group == "Per core" && s.Value > 0).ToList();
                    if (perCore.Count > 1)
                    {
                        var slow = perCore.MinBy(s => s.Value)!; double best = perCore.Max(s => s.Value);
                        // Cores of different types (P/E cores, CCDs) differ a lot; only flag a single outlier among similar cores.
                        double median = perCore.Select(s => s.Value).OrderBy(v => v).ElementAt(perCore.Count / 2);
                        if (slow.Value < median * 0.75 && perCore.Count(s => s.Value < median * 0.75) <= Math.Max(1, perCore.Count / 8))
                            f.Add(new Finding { Severity = Severity.Warning, Component = Component.Cpu, Title = $"{slow.Name} is much slower than the others", Detail = $"{slow.Value:0} vs typically {median:0} pts/s. That core may be throttling, parked, or held back by a BIOS/firmware setting." });
                    }
                    break;
                }
                case StepVariants.LightLoad when cpu.ErrorCount > 0:
                    f.Add(new Finding
                    {
                        Severity = Severity.Critical, Component = Component.Cpu, Title = "CPU made errors at idle / light load",
                        Detail = "Errors that appear only at light load point to an undervolt or Curve Optimizer value that is too low for low-load (high boost, low voltage) conditions, or to power-saving states. " + cpu.Info.GetValueOrDefault("Errors by core", ""),
                    });
                    break;
                case StepVariants.PsuSpike:
                    if (step.Status.Contains("Pass", StringComparison.OrdinalIgnoreCase) || step.Status.Contains("Complete", StringComparison.OrdinalIgnoreCase))
                        f.Add(new Finding { Severity = Severity.Info, Title = "Power supply handled the load spikes", Detail = $"{cpu.SubScores.FirstOrDefault(s => s.Name == "Load spikes survived")?.Value ?? 0:0} jumps between idle and full CPU + GPU load without a shutdown." });
                    break;
            }
        }
        if (r.Crash?.StepName == StepVariants.PsuSpikeName)
            f.Add(new Finding
            {
                Severity = Severity.Critical, Title = "The PC shut down during the power-supply load-spike test",
                Detail = "Sudden jumps from idle to full CPU + GPU load are exactly what weak, ageing or overloaded power supplies can't handle (their protection switches the PC off). Suspect the power supply first.",
            });
    }

    private static void Power(RunResult r, List<Finding> f)
    {
        if (r.KeyStats.TryGetValue(KeyMetrics.Rail12V, out var v12) && v12.Min > 5 && v12.Min < 11.4)
            f.Add(new Finding { Severity = Severity.Warning, Title = $"+12V rail dropped to {v12.Min:0.00} V", Detail = "ATX spec minimum is 11.4 V. Motherboard readings are approximate, but a low reading under load can mean a weak power supply." });
        if (r.KeyStats.TryGetValue(KeyMetrics.CpuPower, out var cp) && r.KeyStats.TryGetValue(KeyMetrics.GpuPower, out var gp))
            f.Add(new Finding { Severity = Severity.Info, Title = $"Peak CPU + GPU power ≈ {cp.Max + gp.Max:0} W", Detail = $"CPU {cp.Max:0} W + GPU {gp.Max:0} W (plus ~50-100 W for the rest of the system). Your PSU should be rated comfortably above this." });
    }
}
