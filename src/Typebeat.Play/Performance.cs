using typebeat.Game.Beatmaps;
using typebeat.Game.Rulesets.Scoring;
using typebeat.Game.Rulesets.TypeBeat;
using typebeat.Game.Beatmaps.ControlPoints;
using typebeat.Game.Replays;
using typebeat.Game.Rulesets.Mods;
using typebeat.Game.Rulesets.TypeBeat.Beatmaps;
using typebeat.Game.Rulesets.TypeBeat.Gameplay;
using typebeat.Game.Rulesets.TypeBeat.Mods;
using typebeat.Game.Rulesets.TypeBeat.Objects;
using typebeat.Game.Rulesets.TypeBeat.Replays;
using typebeat.Game.Rulesets.TypeBeat.Scoring;

internal sealed class Performance : IDisposable
{
    private readonly TypingEngine engine;
    private readonly IDisposable feed;
    private readonly TypeBeatReplayScorer.CellRegistry cells;
    public TypeBeatScoreProcessor Live { get; } = new(new TypeBeatRuleset());
    private readonly Replay replay = new();
    private readonly TypeBeatBeatmap beatmap = new();
    private readonly Mod[] mods;

    public Performance(TypingEngine engine, Mod[] selected)
    {
        this.engine = engine;
        mods = selected;
        var map = engine.Beatmap;
        for (int i = 0; i < map.Lines.Count; i++)
        {
            var line = map.Lines[i];
            beatmap.HitObjects.Add(new TypeBeatHitObject
            {
                StartTime = line.StartTime, LineIndex = i, Line = line, Granularity = map.Granularity
            });
        }
        foreach (var mod in mods.OfType<IApplicableAfterBeatmapConversion>()) mod.ApplyToBeatmap(beatmap);
        var points = new ControlPointInfo();
        var difficulty = new BeatmapDifficulty();
        foreach (var hitObject in beatmap.HitObjects)
            hitObject.ApplyDefaults(points,difficulty,CancellationToken.None);
        var headers = TypeBeatReplayRecorder.HeaderFramesFor(engine,-1,false);
        replay.Frames.Add(headers.Config);
        replay.Frames.Add(headers.Extended);

        var lines = beatmap.HitObjects.ToArray();
        foreach (var cell in lines.SelectMany(l => l.NestedHitObjects.OfType<TypeBeatCharObject>()))
            cell.ConfigureJapaneseScoring(engine.JapaneseCharacterTiming,engine.JapaneseInputScoring);
        Live.Mods.Value = mods;
        Live.ApplyBeatmap(beatmap);
        cells = new TypeBeatReplayScorer.CellRegistry(lines);
        feed = TypeBeatComboFeed.Attach(engine,()=>Live,TypoRule.Deferred,Judge,
            seal=>cells.Seal(Live,seal.LineIndex,engine,TypoRule.Deferred));
        engine.HoldTickJudged += Tick;
        engine.HoldTailJudged += Tail;
    }

    private void Judge(CharJudgement j)
    {
        HitResult? Map(JudgementType type) => TypeBeatResultMapping.CellResult(type,TypoRule.Deferred,engine.OffTime);
        if (Map(j.Type) is HitResult result)
            cells.Resolve(Live,j.LineIndex,j.CellIndex,result,j.Phase,
                j.Inputs?.Select(input=>Map(input.Type) ?? HitResult.Miss).ToArray(),j.Upgraded,j.Delta);
    }

    private void Tick(HoldTickJudgement tick)
    {
        if (tick.Neutral) Live.MarkTickComboNeutral(tick.LineIndex,tick.CellIndex,tick.TickIndex);
        cells.ResolveHoldPart(Live,tick.LineIndex,tick.CellIndex,tick.TickIndex,TypeBeatResultMapping.TickResult(tick.Hit));
    }

    private void Tail(HoldTailJudgement tail)
    {
        if (tail.AtSeal) Live.MarkTailComboNeutral(tail.LineIndex,tail.CellIndex);
        cells.ResolveHoldPart(Live,tail.LineIndex,tail.CellIndex,-1,TypeBeatResultMapping.TailResult(tail.Type));
    }

    public void Dispose()
    {
        engine.HoldTickJudged -= Tick;
        engine.HoldTailJudged -= Tail;
        feed.Dispose();
    }

    public void Record(double time, char value)
    {
        if (value != TypeBeatReplayFrame.CONFIG && value != TypeBeatReplayFrame.CONFIG_EXTENDED)
            replay.Frames.Add(new TypeBeatReplayFrame(time,value));
    }

    public TypeBeatReplayAccount Score() =>
        TypeBeatReplayScorer.Score(beatmap,mods,replay,TypoRule.Deferred,ComboRestoreRule.OnFix);
}
