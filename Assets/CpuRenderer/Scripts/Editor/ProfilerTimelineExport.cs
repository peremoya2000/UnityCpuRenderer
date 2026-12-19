using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Unity.Burst;
using Unity.Jobs.LowLevel.Unsafe;
using UnityEditor;
using UnityEditor.Profiling;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.SceneManagement;

public static class ProfilerTimelineExport
{
    private const string STAGE_PREFIX = "CpuRenderer.";
    private const string SCRIPT_METHOD_SUFFIX = "()";
    private const string JOB_SUFFIX = "Job";
    private const string BURST_SUFFIX = " (Burst)";
    private const string WORKER_THREAD_GROUP = "Job";
    private const string EDITOR_LOOP_MARKER = "EditorLoop";
    private const string REPORT_FOLDER = "Logs/ProfilerTimeline";
    private const int GANTT_COLUMNS = 100;

    private static readonly HashSet<string> jobSystemMarkers = new HashSet<string> { "BeginJob", "EndJob", "ScheduleJob", "ScheduleAllocJob" };
    private const int MAIN_LISTING_DEPTH = 3;
    private const int WORKER_LISTING_DEPTH = 1;
    private const double NANOSECONDS_PER_MICROSECOND = 1000.0;

    private struct Sample
    {
        public string Name;
        public long Start;
        public long End;
        public int Depth;
    }

    private class Lane
    {
        public string Name;
        public bool IsMain;
        public List<Sample> Samples = new List<Sample>();
    }

    private class Job
    {
        public string Stage;
        public string Name;
        public long FirstStart = long.MaxValue;
        public long LastEnd = long.MinValue;
        public long Work;
        public long GapBefore;
        public HashSet<int> Lanes = new HashSet<int>();
    }

    private class Frame
    {
        public int Index;
        public long WindowStart;
        public long WindowEnd;
        public bool IsEditorCapture;
        public List<Sample> Stages;
        public List<Lane> Lanes = new List<Lane>();
        public List<Job> Jobs;
        public Dictionary<string, long> Tails = new Dictionary<string, long>();
        public long Window => WindowEnd - WindowStart;
    }

    [MenuItem("CpuRenderer/Export Profiler Timeline")]
    private static void Export()
    {
        if (ProfilerDriver.firstFrameIndex < 0)
        {
            Debug.LogError("The Profiler has no frames. Record some frames in the Profiler window first.");
            return;
        }

        List<Frame> frames = new List<Frame>();
        for (int index = ProfilerDriver.firstFrameIndex; index <= ProfilerDriver.lastFrameIndex; ++index)
        {
            Frame frame = ReadFrame(index);
            if (frame != null) frames.Add(frame);
        }
        if (frames.Count == 0)
        {
            Debug.LogError($"No Profiler frame contains {STAGE_PREFIX}* markers. Record Play Mode with the CpuRenderer running.");
            return;
        }
        if (frames[0].Lanes.Count == 1)
        {
            Debug.LogError($"No thread in the group \"{WORKER_THREAD_GROUP}\" was found. Thread groups seen: {string.Join(", ", ListThreadGroups(frames[0].Index))}.");
            return;
        }

        string path = Path.Combine(REPORT_FOLDER, DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".md");
        Directory.CreateDirectory(REPORT_FOLDER);
        File.WriteAllText(path, BuildReport(frames));
        Debug.Log($"Profiler timeline written to {Path.GetFullPath(path)} ({frames.Count} frames).");
    }

    private static Frame ReadFrame(int frameIndex)
    {
        Frame frame = new Frame { Index = frameIndex };
        using (RawFrameDataView view = ProfilerDriver.GetRawFrameDataView(frameIndex, 0))
        {
            if (view == null || !view.valid) return null;
            frame.Lanes.Add(ReadLane(view, true));
        }

        frame.IsEditorCapture = frame.Lanes[0].Samples.Any(s => s.Name == EDITOR_LOOP_MARKER);
        frame.Stages = frame.Lanes[0].Samples.Where(IsStage).OrderBy(s => s.Start).ToList();
        if (frame.Stages.Count == 0) return null;
        frame.WindowStart = frame.Stages[0].Start;
        frame.WindowEnd = frame.Stages.Max(s => s.End);

        for (int thread = 1; ; ++thread)
        {
            using (RawFrameDataView view = ProfilerDriver.GetRawFrameDataView(frameIndex, thread))
            {
                if (view == null || !view.valid) break;
                if (view.threadGroupName == WORKER_THREAD_GROUP) frame.Lanes.Add(ReadLane(view, false));
            }
        }
        foreach (Lane lane in frame.Lanes)
        {
            lane.Samples.RemoveAll(s => s.End <= frame.WindowStart || s.Start >= frame.WindowEnd);
        }

        BuildJobs(frame);
        return frame;
    }

    private static Lane ReadLane(RawFrameDataView view, bool isMain)
    {
        Lane lane = new Lane { Name = view.threadName, IsMain = isMain };
        Stack<int> remainingChildren = new Stack<int>();
        for (int i = 0; i < view.sampleCount; ++i)
        {
            while (remainingChildren.Count > 0 && remainingChildren.Peek() == 0)
            {
                remainingChildren.Pop();
            }
            if (remainingChildren.Count > 0) remainingChildren.Push(remainingChildren.Pop() - 1);

            long start = (long)view.GetSampleStartTimeNs(i);
            lane.Samples.Add(new Sample
            {
                Name = view.GetSampleName(i) ?? string.Empty,
                Start = start,
                End = start + (long)view.GetSampleTimeNs(i),
                Depth = remainingChildren.Count,
            });
            remainingChildren.Push(view.GetSampleChildrenCount(i));
        }
        return lane;
    }

    private static void BuildJobs(Frame frame)
    {
        Dictionary<string, Job> jobsByKey = new Dictionary<string, Job>();
        for (int laneIndex = 0; laneIndex < frame.Lanes.Count; ++laneIndex)
        {
            foreach (Sample sample in frame.Lanes[laneIndex].Samples)
            {
                if (!IsJob(sample.Name)) continue;
                string stage = StageAt(frame, sample.Start);
                if (stage == null) continue;

                string key = stage + "/" + sample.Name;
                if (!jobsByKey.TryGetValue(key, out Job job))
                {
                    job = new Job { Stage = stage, Name = sample.Name };
                    jobsByKey.Add(key, job);
                }
                job.FirstStart = Math.Min(job.FirstStart, sample.Start);
                job.LastEnd = Math.Max(job.LastEnd, sample.End);
                job.Work += sample.End - sample.Start;
                job.Lanes.Add(laneIndex);
            }
        }

        frame.Jobs = jobsByKey.Values.OrderBy(j => j.FirstStart).ToList();
        foreach (Sample stage in frame.Stages)
        {
            long previousEnd = stage.Start;
            foreach (Job job in frame.Jobs.Where(j => j.Stage == stage.Name))
            {
                job.GapBefore = job.FirstStart - previousEnd;
                previousEnd = job.LastEnd;
            }
            if (previousEnd != stage.Start) frame.Tails[stage.Name] = stage.End - previousEnd;
        }
    }

    private static string BuildReport(List<Frame> frames)
    {
        Frame median = frames.OrderBy(f => f.Window).ElementAt(frames.Count / 2);
        int laneCount = median.Lanes.Count;
        StringBuilder text = new StringBuilder();

        text.AppendLine($"# Profiler timeline: {SceneManager.GetActiveScene().name}, {DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)}");
        text.AppendLine();
        text.AppendLine($"- Frames: {frames.Count} of Profiler frames {ProfilerDriver.firstFrameIndex}–{ProfilerDriver.lastFrameIndex} contain `{STAGE_PREFIX}` markers. Median frame (by renderer window): {median.Index}.");
        text.AppendLine($"- Lanes: main thread + {laneCount - 1} job workers.");
        if (median.IsEditorCapture)
        {
            text.AppendLine($"- Target: Editor Play Mode (the frames contain {EDITOR_LOOP_MARKER}).");
            text.AppendLine($"- Editor settings now: JobWorkerCount {JobsUtility.JobWorkerCount}, Burst {OnOff(BurstCompiler.Options.EnableBurstCompilation)}, " +
                            $"Burst safety checks {OnOff(BurstCompiler.Options.EnableBurstSafetyChecks)}, Jobs Debugger {OnOff(JobsUtility.JobDebuggerEnabled)}, Deep Profile {OnOff(ProfilerDriver.deepProfiling)}.");
        }
        else
        {
            text.AppendLine($"- Target: player build (the frames contain no {EDITOR_LOOP_MARKER}). No safety checks or Jobs Debugger.");
        }
        text.AppendLine($"- Unity {Application.unityVersion}, {SystemInfo.processorType.Trim()}.");
        text.AppendLine("- Timings include Profiler overhead. Compare runs of the same target, view and settings.");
        text.AppendLine();

        AppendJobTable(text, frames, median, laneCount);
        AppendGantt(text, median);
        AppendListing(text, median);
        return text.ToString();
    }

    private static void AppendJobTable(StringBuilder text, List<Frame> frames, Frame median, int laneCount)
    {
        text.AppendLine("## Stages and jobs (µs, median over frames)");
        text.AppendLine();
        text.AppendLine("Gap before: previous job's last sample end (or stage start) → this job's first sample start. " +
                        "Tail: last job sample end → stage end. Wall: first sample start → last sample end, on any lane. " +
                        $"Work: sample time summed over lanes. Fill: Work / (Wall × {laneCount} lanes).");
        text.AppendLine();
        text.AppendLine("| Stage / job | Gap before | Wall | Work | Lanes | Fill % |");
        text.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: |");

        double roundTrips = 0;
        double jobWall = 0;
        foreach (Sample stage in median.Stages)
        {
            double span = Median(frames.SelectMany(f => f.Stages.Where(s => s.Name == stage.Name)).Select(s => Microseconds(s.End - s.Start)));
            text.AppendLine($"| **{ShortName(stage.Name)}** (span) | | {F(span)} | | | |");

            foreach (Job job in median.Jobs.Where(j => j.Stage == stage.Name))
            {
                List<Job> matches = frames.SelectMany(f => f.Jobs.Where(j => j.Stage == job.Stage && j.Name == job.Name)).ToList();
                double gap = Median(matches.Select(j => Microseconds(j.GapBefore)));
                double wall = Median(matches.Select(j => Microseconds(j.LastEnd - j.FirstStart)));
                double work = Median(matches.Select(j => Microseconds(j.Work)));
                double lanes = Median(matches.Select(j => (double)j.Lanes.Count));
                roundTrips += gap;
                jobWall += wall;
                text.AppendLine($"| · {job.Name} | {F(gap)} | {F(wall)} | {F(work)} | {F(lanes, "F0")} | {F(100 * work / (wall * laneCount), "F0")} |");
            }

            if (median.Tails.ContainsKey(stage.Name))
            {
                double tail = Median(frames.Where(f => f.Tails.ContainsKey(stage.Name)).Select(f => Microseconds(f.Tails[stage.Name])));
                roundTrips += tail;
                text.AppendLine($"| · tail | {F(tail)} | | | | |");
            }
        }

        double window = Median(frames.Select(f => Microseconds(f.Window)));
        double betweenStages = Median(frames.Select(f => Microseconds(f.Window - f.Stages.Sum(s => s.End - s.Start))));
        text.AppendLine();
        text.AppendLine($"- Renderer window (first stage start → last stage end): {F(window)} µs.");
        text.AppendLine($"- Summed job wall time: {F(jobWall)} µs.");
        text.AppendLine($"- Summed gaps + tails: {F(roundTrips)} µs. This is the most that chaining the jobs could save.");
        text.AppendLine($"- Main thread between stages: {F(betweenStages)} µs.");
        text.AppendLine("- These are sums of per-row medians, so they are approximate.");
        text.AppendLine();
    }

    private static void AppendGantt(StringBuilder text, Frame frame)
    {
        Dictionary<string, char> letters = AssignLetters(frame.Stages);
        double columnNanoseconds = frame.Window / (double)GANTT_COLUMNS;

        text.AppendLine($"## Timeline of the median frame (frame {frame.Index})");
        text.AppendLine();
        text.AppendLine($"One column = {F(columnNanoseconds / NANOSECONDS_PER_MICROSECOND)} µs. " +
                        "Uppercase: a job sample is running. Lowercase (main thread): inside a stage, no job running. " +
                        "`-`: main thread between stages. `.`: idle.");
        text.AppendLine();
        text.AppendLine("Legend: " + string.Join(", ", letters.Select(pair => $"{pair.Value} = {ShortName(pair.Key)}")) + ".");
        text.AppendLine();
        text.AppendLine("```");
        foreach (Lane lane in frame.Lanes)
        {
            StringBuilder row = new StringBuilder();
            for (int column = 0; column < GANTT_COLUMNS; ++column)
            {
                long time = frame.WindowStart + (long)((column + 0.5) * columnNanoseconds);
                row.Append(GanttCharacter(frame, lane, time, letters));
            }
            text.AppendLine($"{lane.Name,-16} |{row}|");
        }
        text.AppendLine("```");
        text.AppendLine();
    }

    private static char GanttCharacter(Frame frame, Lane lane, long time, Dictionary<string, char> letters)
    {
        string stage = StageAt(frame, time);
        if (stage == null) return lane.IsMain ? '-' : '.';
        if (lane.Samples.Any(s => IsJob(s.Name) && s.Start <= time && time < s.End)) return letters[stage];
        return lane.IsMain ? char.ToLowerInvariant(letters[stage]) : '.';
    }

    private static void AppendListing(StringBuilder text, Frame frame)
    {
        text.AppendLine("## Samples of the median frame (µs from the renderer window start)");
        text.AppendLine();
        text.AppendLine("Gap: time since the previous sample at the lane's top depth ended.");
        foreach (Lane lane in frame.Lanes)
        {
            List<Sample> listed;
            int baseDepth;
            if (lane.IsMain)
            {
                baseDepth = frame.Stages[0].Depth;
                listed = lane.Samples.Where(s => s.Start >= frame.WindowStart && s.Depth >= baseDepth && s.Depth <= baseDepth + MAIN_LISTING_DEPTH).ToList();
            }
            else
            {
                listed = lane.Samples.Where(s => s.Start > frame.WindowStart || s.End < frame.WindowEnd).ToList();
                baseDepth = listed.Count > 0 ? listed.Min(s => s.Depth) : 0;
                listed.RemoveAll(s => s.Depth > baseDepth + WORKER_LISTING_DEPTH);
            }

            text.AppendLine();
            text.AppendLine($"### {lane.Name}");
            text.AppendLine();
            text.AppendLine("```");
            text.AppendLine($"{"Start",9} {"Duration",9} {"Gap",9}  Sample");
            long previousEnd = frame.WindowStart;
            foreach (Sample sample in listed)
            {
                string gap = "";
                if (sample.Depth == baseDepth)
                {
                    gap = F(Microseconds(sample.Start - previousEnd));
                    previousEnd = sample.End;
                }
                text.AppendLine($"{F(Microseconds(sample.Start - frame.WindowStart)),9} {F(Microseconds(sample.End - sample.Start)),9} {gap,9}  " +
                                new string(' ', 2 * (sample.Depth - baseDepth)) + sample.Name);
            }
            if (listed.Count == 0) text.AppendLine("(idle)");
            text.AppendLine("```");
        }
    }

    private static Dictionary<string, char> AssignLetters(List<Sample> stages)
    {
        Dictionary<string, char> letters = new Dictionary<string, char>();
        foreach (Sample stage in stages)
        {
            if (letters.ContainsKey(stage.Name)) continue;
            char letter = ShortName(stage.Name).Select(char.ToUpperInvariant).FirstOrDefault(c => char.IsLetter(c) && !letters.ContainsValue(c));
            Debug.Assert(letter != default(char), $"No free letter for stage {stage.Name}.");
            letters.Add(stage.Name, letter);
        }
        return letters;
    }

    private static List<string> ListThreadGroups(int frameIndex)
    {
        List<string> groups = new List<string>();
        for (int thread = 0; ; ++thread)
        {
            using (RawFrameDataView view = ProfilerDriver.GetRawFrameDataView(frameIndex, thread))
            {
                if (view == null || !view.valid) break;
                groups.Add($"{view.threadGroupName}/{view.threadName}");
            }
        }
        return groups;
    }

    private static bool IsStage(Sample sample)
    {
        return sample.Name.StartsWith(STAGE_PREFIX, StringComparison.Ordinal) && !sample.Name.EndsWith(SCRIPT_METHOD_SUFFIX, StringComparison.Ordinal);
    }

    private static bool IsJob(string name)
    {
        string bareName = name.EndsWith(BURST_SUFFIX, StringComparison.Ordinal) ? name.Substring(0, name.Length - BURST_SUFFIX.Length) : name;
        return bareName.EndsWith(JOB_SUFFIX, StringComparison.Ordinal) && !jobSystemMarkers.Contains(bareName);
    }

    private static string StageAt(Frame frame, long time)
    {
        foreach (Sample stage in frame.Stages)
        {
            if (stage.Start <= time && time < stage.End) return stage.Name;
        }
        return null;
    }

    private static string ShortName(string stageName) => stageName.Substring(STAGE_PREFIX.Length);

    private static double Microseconds(long nanoseconds) => nanoseconds / NANOSECONDS_PER_MICROSECOND;

    private static double Median(IEnumerable<double> values)
    {
        List<double> sorted = values.OrderBy(v => v).ToList();
        return sorted[sorted.Count / 2];
    }

    private static string F(double value, string format = "F1") => value.ToString(format, CultureInfo.InvariantCulture);

    private static string OnOff(bool value) => value ? "on" : "off";
}
