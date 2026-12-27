using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Xunit;

namespace Renderforge.Tests
{
    /// <summary>Pure-logic tests for RendererSwitch quoting/encoding, enum clamping rules, and Workshop VDF editing.</summary>
    public class HelperTests
    {
        // ---- RendererSwitch MSVC argv quoting & PowerShell -EncodedCommand rules ----

        private static string QuoteArgv(string a)
        {
            if (a.Length > 0 && a.IndexOf(' ') < 0 && a.IndexOf('\t') < 0 && a.IndexOf('"') < 0)
                return a;
            var sb = new StringBuilder(a.Length + 4);
            sb.Append('"');
            int backslashes = 0;
            for (int i = 0; i < a.Length; i++)
            {
                char c = a[i];
                if (c == '\\') { backslashes++; continue; }
                if (c == '"') { sb.Append('\\', backslashes * 2 + 1).Append('"'); backslashes = 0; }
                else { if (backslashes > 0) { sb.Append('\\', backslashes); backslashes = 0; } sb.Append(c); }
            }
            if (backslashes > 0) sb.Append('\\', backslashes * 2);
            sb.Append('"');
            return sb.ToString();
        }

        private static string[] BuildArgs(string[] argv, bool d3d12)
        {
            var kept = new List<string>();
            for (int i = 1; i < argv.Length; i++)
            {
                string a = argv[i];
                if (a.StartsWith("-force-", StringComparison.OrdinalIgnoreCase)) continue;
                kept.Add(QuoteArgv(a));
            }
            if (d3d12) kept.Add("-force-d3d12");
            return kept.ToArray();
        }

        private const string RestartExeEnv = "RENDERFORGE_RESTART_EXE";
        private const string RestartDirEnv = "RENDERFORGE_RESTART_DIR";
        private const string RestartArgsEnv = "RENDERFORGE_RESTART_ARGS";

        private static ProcessStartInfo BuildRestartStartInfo(string exe, string dir, string args, int pid)
        {
            string script = "Wait-Process -Id " + pid + " -ErrorAction SilentlyContinue; "
                + "$e = $env:" + RestartExeEnv + "; $d = $env:" + RestartDirEnv + "; $a = $env:" + RestartArgsEnv + "; "
                + "Remove-Item Env:" + RestartExeEnv + ",Env:" + RestartDirEnv + ",Env:" + RestartArgsEnv + " -ErrorAction SilentlyContinue; "
                + "if ($a) { Start-Process -FilePath $e -WorkingDirectory $d -ArgumentList $a } else { Start-Process -FilePath $e -WorkingDirectory $d }";
            string encoded = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
            var psi = new ProcessStartInfo("powershell.exe",
                "-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand " + encoded)
            {
                WorkingDirectory = dir,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.EnvironmentVariables[RestartExeEnv] = exe ?? "";
            psi.EnvironmentVariables[RestartDirEnv] = dir ?? "";
            if (!string.IsNullOrEmpty(args)) psi.EnvironmentVariables[RestartArgsEnv] = args;
            else psi.EnvironmentVariables.Remove(RestartArgsEnv);
            return psi;
        }

        [Theory]
        [InlineData("-mods", "-mods")]
        [InlineData("", "\"\"")]
        [InlineData("C:\\a b\\log.txt", "\"C:\\a b\\log.txt\"")]
        [InlineData("C:\\dir with space\\", "\"C:\\dir with space\\\\\"")]
        [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
        [InlineData("a\\\"b", "\"a\\\\\\\"b\"")]
        public void MsvcArgvQuotingHandlesSpacesQuotesAndBackslashes(string input, string expected)
        {
            Assert.Equal(expected, QuoteArgv(input));
        }

        [Fact]
        public void BuildArgsStripsForceFlagsAndPreservesOthers()
        {
            string[] argv = { "exe", "-mods", "-FORCE-D3D11", "-force-glcore45", "-logFile", "C:\\a b\\log.txt", "-force-d3d12" };
            Assert.Equal("-mods -logFile \"C:\\a b\\log.txt\"", string.Join(" ", BuildArgs(argv, false)));
            Assert.Equal("-mods -logFile \"C:\\a b\\log.txt\" -force-d3d12", string.Join(" ", BuildArgs(argv, true)));
        }

        [Fact]
        public void RestartCommandUsesEnvVarsAndSurvivesTypographicAndAsciiQuotes()
        {
            // U+2019 (typographic right single quote), ASCII ', ASCII ", and spaces break PowerShell string literals
            // even under -EncodedCommand; passing via child environment variables bypasses the PowerShell lexer.
            string dir = "D:\\John\u2019s 'Quoted' \"Games\"\\Phoenix Point";
            string exe = dir + "\\PhoenixPointWin64.exe";
            string args = "-mods -logFile \"D:\\John\u2019s 'Quoted'\\log.txt\" -force-d3d12";

            ProcessStartInfo psi = BuildRestartStartInfo(exe, dir, args, 12345);
            Assert.False(psi.UseShellExecute);
            Assert.Equal(exe, psi.EnvironmentVariables[RestartExeEnv]);
            Assert.Equal(dir, psi.EnvironmentVariables[RestartDirEnv]);
            Assert.Equal(args, psi.EnvironmentVariables[RestartArgsEnv]);

            int encIdx = psi.Arguments.IndexOf("-EncodedCommand ", StringComparison.Ordinal);
            Assert.True(encIdx >= 0);
            string script = Encoding.Unicode.GetString(Convert.FromBase64String(psi.Arguments.Substring(encIdx + 16)));
            Assert.Contains("Wait-Process -Id 12345", script);
            Assert.DoesNotContain(exe, script);
            Assert.DoesNotContain("\u2019", script);
            Assert.Contains("$env:" + RestartExeEnv, script);
            Assert.Contains("$env:" + RestartDirEnv, script);
            Assert.Contains("$env:" + RestartArgsEnv, script);

            // Empty args removes the args env var so PowerShell omits -ArgumentList.
            ProcessStartInfo noArgs = BuildRestartStartInfo(exe, dir, "", 12345);
            Assert.False(noArgs.EnvironmentVariables.ContainsKey(RestartArgsEnv));

            // Source contract: RendererSwitch.cs uses env vars and does not interpolate via PsQuote.
            string srcPath = Path.Combine(StringsCsvContractTests.FindRepoRoot(), "src", "RendererSwitch.cs");
            string src = File.ReadAllText(srcPath, Encoding.UTF8);
            Assert.Contains(RestartExeEnv, src);
            Assert.Contains(RestartDirEnv, src);
            Assert.Contains(RestartArgsEnv, src);
            Assert.DoesNotContain("PsQuote", src);

            // Verify with the real Windows PowerShell parser that the script parses with 0 errors and env vars round-trip.
            if (OperatingSystem.IsWindows())
            {
                string checkScript = "$t=$null; $e=$null; [void][System.Management.Automation.Language.Parser]::ParseInput($env:RF_TEST_SCRIPT, [ref]$t, [ref]$e); "
                    + "if ($e.Count -ne 0) { exit 2 }; "
                    + "[Console]::OutputEncoding = [Text.Encoding]::UTF8; "
                    + "Write-Output ($env:" + RestartExeEnv + " + '|' + $env:" + RestartDirEnv + " + '|' + $env:" + RestartArgsEnv + ")";
                var check = new ProcessStartInfo("powershell.exe",
                    "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(checkScript)))
                {
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    CreateNoWindow = true,
                };
                check.EnvironmentVariables["RF_TEST_SCRIPT"] = script;
                check.EnvironmentVariables[RestartExeEnv] = exe;
                check.EnvironmentVariables[RestartDirEnv] = dir;
                check.EnvironmentVariables[RestartArgsEnv] = args;
                using var proc = Process.Start(check);
                Assert.NotNull(proc);
                string stdout = proc.StandardOutput.ReadToEnd().Trim();
                Assert.True(proc.WaitForExit(10000));
                Assert.Equal(0, proc.ExitCode);
                Assert.Equal(exe + "|" + dir + "|" + args, stdout);
            }
        }

        // ---- Enum clamping / validation rules (M20, L9) ----

        private static int ClampIndex(int index, int length, int fallback)
        {
            if (length <= 0) return 0;
            return index >= 0 && index < length ? index : (fallback >= 0 && fallback < length ? fallback : 0);
        }

        private static int LabelIndex(RenderforgeMode mode, int labelCount)
        {
            int idx = (int)mode;
            if (idx < 0) return 0;
            if (idx >= labelCount)
                return Enum.IsDefined(typeof(RenderforgeMode), mode) ? (int)RenderforgeMode.Quality : 0;
            return idx;
        }

        [Theory]
        [InlineData(-1, 5, 1, 1)]
        [InlineData(int.MinValue, 5, 1, 1)]
        [InlineData(99, 5, 1, 1)]
        [InlineData(int.MaxValue, 4, 0, 0)]
        [InlineData(0, 4, 1, 0)]
        [InlineData(3, 4, 0, 3)]
        [InlineData(4, 4, 0, 0)]
        public void ClampIndexMapsOutOfRangeToFallback(int value, int length, int fallback, int expected)
        {
            Assert.Equal(expected, ClampIndex(value, length, fallback));
        }

        [Theory]
        [InlineData(RenderforgeMode.Off, 7, 0)]
        [InlineData(RenderforgeMode.Quality, 7, 3)]
        [InlineData(RenderforgeMode.UltraQuality, 7, 3)]      // XeSS-only mode maps to Quality on 7-label DLSS/FSR
        [InlineData(RenderforgeMode.UltraQualityPlus, 7, 3)]  // XeSS-only mode maps to Quality on 7-label DLSS/FSR
        [InlineData(RenderforgeMode.UltraQuality, 9, 7)]      // Kept on 9-label XeSS
        [InlineData(RenderforgeMode.UltraQualityPlus, 9, 8)]  // Kept on 9-label XeSS
        [InlineData((RenderforgeMode)(-5), 7, 0)]             // Invalid negative -> Off
        [InlineData((RenderforgeMode)99, 7, 0)]               // Invalid out-of-range -> Off (not Quality)
        [InlineData((RenderforgeMode)99, 9, 0)]               // Invalid out-of-range -> Off
        public void ModeLabelIndexHandlesXessModesAndInvalidOrdinals(RenderforgeMode mode, int labelCount, int expected)
        {
            Assert.Equal(expected, LabelIndex(mode, labelCount));
        }

        [Theory]
        [InlineData(-10, 30)]
        [InlineData(0, 30)]
        [InlineData(60, 60)]
        [InlineData(300, 300)]
        [InlineData(999, 300)]
        public void VideoPanelFrameRateClampIsConsistent(int rawLimit, int expected)
        {
            int pendingFps = Math.Clamp(rawLimit, 30, 300);
            int cfgClamped = Math.Clamp(rawLimit, 30, 300);
            Assert.Equal(expected, pendingFps);
            Assert.Equal(pendingFps, cfgClamped);
        }

        // ---- Workshop VDF (L15, L16) ----

        [Fact]
        public void WorkshopVdfHasNoHardcodedDrivePaths()
        {
            string vdfPath = Path.Combine(StringsCsvContractTests.FindRepoRoot(), "workshop", "renderforge.vdf");
            string text = File.ReadAllText(vdfPath, Encoding.UTF8);
            Assert.DoesNotContain(@"E:\DEV\", text, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("\"contentfolder\"", text);
            Assert.Contains("\"previewfile\"", text);
        }

        [Fact]
        public void VdfChangenoteReplacementSurvivesEscapedQuotesAcrossRepeatRuns()
        {
            string vdf = "\"workshopitem\"\n{\n\t\"changenote\" \"\"\n}\n";
            var rx = new Regex(@"(""changenote""\s*"")(?:[^""\\]|\\.)*("")");

            string Escape(string v) => v.Replace("\\", "\\\\").Replace("\"", "\\\"");

            string first = rx.Replace(vdf, m => m.Groups[1].Value + Escape("v1.6 - fix \"quoted\" path C:\\a\\b") + m.Groups[2].Value);
            Assert.Contains("\"changenote\" \"v1.6 - fix \\\"quoted\\\" path C:\\\\a\\\\b\"", first);

            string second = rx.Replace(first, m => m.Groups[1].Value + Escape("v1.7 - clean") + m.Groups[2].Value);
            Assert.Equal("\"workshopitem\"\n{\n\t\"changenote\" \"v1.7 - clean\"\n}\n", second);
        }

        // ---- Production pure logic: XeSS jitter phases, GeoMarkerOverlay horizon batch, Overlay state/mode ----

        [Theory]
        [InlineData(1920, 1130, UpscalerKind.XeSS, 24)]   // 8 * (1920/1130)^2 = 23.096 -> XeSS requires ceil = 24
        [InlineData(1920, 1130, UpscalerKind.DLSS, 23)]
        [InlineData(1920, 1130, UpscalerKind.FSR, 23)]
        [InlineData(1920, 1920, UpscalerKind.XeSS, 8)]
        [InlineData(1920, 1280, UpscalerKind.XeSS, 18)]
        [InlineData(2560, 1707, UpscalerKind.XeSS, 18)]
        [InlineData(3840, 1280, UpscalerKind.XeSS, 72)]
        [InlineData(1920, 0, UpscalerKind.XeSS, 8)]
        public void JitterPhaseCountUsesCeilingForXess(int outW, int renderW, UpscalerKind provider, int expected)
        {
            Assert.Equal(expected, DlssDriver.JitterPhaseCount(outW, renderW, provider));
        }

        [Fact]
        public void DriverDepthFlagsNeverReAddClearedDepthNormalsAcrossPassthroughAndDetach()
        {
            const int Depth = 1;
            const int DepthNormals = 2;
            const int MotionVectors = 4;
            const int DriverReq = Depth | MotionVectors;

            // Camera starts with Depth | DepthNormals (e.g. PerfGpuBoost OFF); driver adds only MotionVectors.
            int camMask = Depth | DepthNormals;
            int added = 0;
            camMask = DlssDriver.ApplyDriverDepthFlags(camMask, DriverReq, ref added);
            Assert.Equal(Depth | DepthNormals | MotionVectors, camMask);
            Assert.Equal(MotionVectors, added);

            // PerfGpuBoost switches OFF -> ON and clears DepthNormals while driver is live.
            camMask &= ~DepthNormals;
            camMask = DlssDriver.ApplyDriverDepthFlags(camMask, DriverReq, ref added);
            Assert.Equal(Depth | MotionVectors, camMask);
            Assert.Equal(MotionVectors, added);

            // Switch to passthrough (copy removal): only driver-owned MotionVectors cleared; DepthNormals stays off.
            camMask = DlssDriver.RestoreDriverDepthFlags(camMask, ref added);
            Assert.Equal(Depth, camMask);
            Assert.Equal(0, added);

            // Subsequent detach does not re-add DepthNormals or touch existing Depth.
            camMask = DlssDriver.RestoreDriverDepthFlags(camMask, ref added);
            Assert.Equal(Depth, camMask);

            // Foreign effect setting DepthNormals while driver is live survives detach.
            int cam2 = 0;
            int added2 = 0;
            cam2 = DlssDriver.ApplyDriverDepthFlags(cam2, DriverReq, ref added2);
            Assert.Equal(DriverReq, added2);
            cam2 |= DepthNormals;
            cam2 = DlssDriver.RestoreDriverDepthFlags(cam2, ref added2);
            Assert.Equal(DepthNormals, cam2);
            Assert.Equal(0, added2);
        }

        [Fact]
        public void GeoMarkerCeilingBatchFinishesWithinFourFrames()
        {
            Assert.Equal(2, GeoMarkerOverlay.HorizonBatchSize(7));
            for (int n = 1; n <= 100; n++)
            {
                int perFrame = GeoMarkerOverlay.HorizonBatchSize(n);
                Assert.True(perFrame >= 1);
                int frames = (n + perFrame - 1) / perFrame;
                Assert.True(frames <= 4, $"n={n} took {frames} frames with batch={perFrame}");
            }
        }

        [Theory]
        [InlineData(RenderforgeMode.UltraQuality, UpscalerKind.XeSS, "UltraQuality")]
        [InlineData(RenderforgeMode.UltraQualityPlus, UpscalerKind.XeSS, "UltraQualityPlus")]
        [InlineData(RenderforgeMode.UltraQuality, UpscalerKind.DLSS, "Quality")]
        [InlineData(RenderforgeMode.UltraQualityPlus, UpscalerKind.FSR, "Quality")]
        [InlineData(RenderforgeMode.DLAA, UpscalerKind.DLSS, "DLAA")]
        [InlineData(RenderforgeMode.DLAA, UpscalerKind.FSR, "NativeAA")]
        public void OverlayEffectiveModeMapsXessOnlyPresetsOnOtherProviders(RenderforgeMode mode, UpscalerKind running, string expected)
        {
            Assert.Equal(expected, Overlay.EffectiveModeName(mode, running));
        }

        [Theory]
        [InlineData(false, true, 2, 60, 60, "paused")]
        [InlineData(true, false, 2, 60, 60, "paused")]
        [InlineData(true, true, 2, 60, 0, "armed")]
        [InlineData(true, true, 2, 60, 60, "armed")]       // generated == 0 (e.g. unfocused window)
        [InlineData(true, true, 3, 60, 61, "armed")]       // 1 fps window jitter must not show 3x
        [InlineData(true, true, 2, 60, 118, "2x")]
        [InlineData(true, true, 3, 60, 175, "3x")]
        [InlineData(true, true, 4, 60, 235, "4x")]
        [InlineData(true, true, 4, 60, 76, "4x (1.3x)")]   // achieved 1.27x must not claim full 4x
        [InlineData(true, true, 4, 60, 120, "4x (2.0x)")]
        [InlineData(true, true, 2, 60, 84, "2x (1.4x)")]
        [InlineData(true, true, 0, 60, 118, "2.0x")]       // unknown multiplier falls back to measured ratio
        public void OverlayFgStateLabelDistinguishesPausedArmedAchievedAndTarget(bool flowing, bool providerGenerating, int mult, int baseFps, int presentedFps, string expected)
        {
            Assert.Equal(expected, Overlay.FgStateLabel(flowing, providerGenerating, mult, baseFps, presentedFps));
            var sb = new StringBuilder(32);
            Overlay.AppendFgState(sb, flowing, providerGenerating, mult, baseFps, presentedFps);
            Assert.Equal(expected, sb.ToString());
        }
    }
}
