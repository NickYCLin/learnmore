import pytest

from learnmore_api import main


def test_global_sequence_cannot_split_one_acoustic_word_between_lines(monkeypatch):
    monkeypatch.setattr(main, "get_kakasi_converter", lambda: None)
    lyrics = [main.HighAccuracyLyricLine(lyricId=1, japanese="花", currentStart=1),
              main.HighAccuracyLyricLine(lyricId=2, japanese="空", currentStart=2)]
    segments = [main.WhisperSegment(index=1, start=10, end=14, text="花空",
                words=[main.WhisperWord(index=1, start=10, end=14, text="花空")])]

    aligned = main.align_high_accuracy_lyrics_to_asr_sequence(lyrics, segments, 30)

    assert not any(main.is_reliable_audio_alignment(line) for line in aligned)


def test_global_sequence_does_not_manufacture_end_for_overlapping_words(monkeypatch):
    monkeypatch.setattr(main, "get_kakasi_converter", lambda: None)
    lyrics = [main.HighAccuracyLyricLine(lyricId=1, japanese="花", currentStart=1),
              main.HighAccuracyLyricLine(lyricId=2, japanese="空", currentStart=2)]
    segments = [main.WhisperSegment(index=1, start=10, end=14, text="花空", words=[
        main.WhisperWord(index=1, start=10, end=14, text="花"),
        main.WhisperWord(index=2, start=10, end=13, text="空")])]

    aligned = main.align_high_accuracy_lyrics_to_asr_sequence(lyrics, segments, 30)

    assert main.is_reliable_audio_alignment(aligned[0])
    assert not main.is_reliable_audio_alignment(aligned[1])


def test_monotonic_adjustment_cannot_keep_acoustic_verification():
    rows = [main.AlignedLyricLine(lyricId=1, japanese="花", start=20, end=24,
                                 source="current_timestamp_context", score=0.34),
            main.AlignedLyricLine(lyricId=2, japanese="空", start=10, end=14,
                                 source="whisper_global_sequence_match", score=1)]

    adjusted = main.enforce_monotonic_times(rows, 30)

    assert not main.is_reliable_audio_alignment(adjusted[1])
    assert rows[1].start == 10


def test_unchanged_acoustic_anchor_retains_verification():
    row = main.AlignedLyricLine(lyricId=1, japanese="花", start=10, end=14,
                               source="whisper_global_sequence_match", score=1)

    adjusted = main.enforce_monotonic_times([row], 30)

    assert adjusted[0] == row
    assert main.is_reliable_audio_alignment(adjusted[0])


@pytest.mark.parametrize("start,end", [(10, 10), (10, 9), (-1, 10), (10, 31)])
def test_global_sequence_rejects_invalid_raw_word_times(monkeypatch, start, end):
    monkeypatch.setattr(main, "get_kakasi_converter", lambda: None)
    lyrics = [main.HighAccuracyLyricLine(lyricId=1, japanese="花", currentStart=1)]
    segments = [main.WhisperSegment(index=1, start=0, end=30, text="花",
                words=[main.WhisperWord(index=1, start=start, end=end, text="花")])]

    aligned = main.align_high_accuracy_lyrics_to_asr_sequence(lyrics, segments, 30)

    assert not main.is_reliable_audio_alignment(aligned[0])


def test_forced_sequence_cannot_promote_shared_word_to_verified(monkeypatch):
    monkeypatch.setattr(main, "get_kakasi_converter", lambda: None)
    lyrics = [main.HighAccuracyLyricLine(lyricId=1, japanese="花", currentStart=10),
              main.HighAccuracyLyricLine(lyricId=2, japanese="空", currentStart=11)]
    segment = main.WhisperSegment(index=1, start=10, end=14, text="花空",
                words=[main.WhisperWord(index=1, start=10, end=14, text="花空")])
    segment._forced_lyric_alignment = True

    aligned = main.build_internal_forced_sequence_alignment_by_id(lyrics, [segment], 30)

    assert aligned == {}


def alignment_fixture(texts, starts, missing=()):
    lyrics = [
        main.HighAccuracyLyricLine(lyricId=i, japanese=text, currentStart=start)
        for i, (text, start) in enumerate(zip(texts, starts, strict=True), 1)
    ]
    rows = [
        main.AlignedLyricLine(
            lyricId=line.lyricId, japanese=line.japanese, start=line.currentStart, end=line.currentStart + 0.2,
            source="current_timestamp_context" if line.lyricId in missing else "whisperx_word_match",
            score=0.34 if line.lyricId in missing else 1.0,
        )
        for line in lyrics
    ]
    return lyrics, rows


def acoustic_segment(text, start, duration=0.3):
    word = main.WhisperWord(index=1, text=text, start=start, end=start + duration)
    return main.WhisperSegment(index=1, text=text, start=start, end=word.end, words=[word])


@pytest.mark.parametrize("second_existing", [5.410, 5.414])
def test_repeated_start_is_recovered_from_distinct_acoustic_occurrences(second_existing):
    lyrics, rows = alignment_fixture(
        ["点検開始", "青い試験紙", "青い試験紙", "測定終了"],
        [1.0, 5.41, second_existing, 16.0],
    )
    segments = [acoustic_segment("青い試験紙", 5.41), acoustic_segment("青い試験紙", 8.65)]

    recovered = main.recover_acoustic_alignment(lyrics, rows, segments, 20.0, whisperx=True)

    assert [row.start for row in recovered] == [1.0, 5.41, 8.65, 16.0]
    assert all(main.is_reliable_audio_alignment(row) for row in recovered)
    assert all(a < b for a, b in zip(
        [main.alignment_centisecond(row.start) for row in recovered[:-1]],
        [main.alignment_centisecond(row.start) for row in recovered[1:]], strict=True,
    ))
    assert [row.japanese for row in recovered] == [line.japanese for line in lyrics]


@pytest.mark.parametrize("character_confidence", [0.95, 0.30, None])
def test_shared_word_can_only_split_with_confirmed_character_times(character_confidence):
    lyrics, rows = alignment_fixture(["点検開始", "はこ", "いろ", "測定終了"], [1.0, 5.4, 5.4, 9.0])
    raw = {"text": "はこいろ", "start": 5.4, "end": 6.0, "words": [
        {"word": "はこいろ", "start": 5.4, "end": 6.0, "score": 0.95},
    ]}
    if character_confidence is not None:
        raw["chars"] = [
            {"char": char, "start": start, "end": end, "score": character_confidence}
            for char, start, end in zip("はこいろ", [5.4, 5.5, 5.7, 5.9], [5.5, 5.6, 5.9, 6.0], strict=True)
        ]
    segments = main.convert_whisperx_segments([raw])

    recovered = main.recover_acoustic_alignment(lyrics, rows, segments, 10.0)

    assert "_observed_characters" not in segments[0].model_dump()
    if character_confidence == 0.95:
        assert [row.start for row in recovered] == [1.0, 5.4, 5.7, 9.0]
        assert all(main.is_reliable_audio_alignment(row) for row in recovered)
    else:
        assert [row.start for row in recovered] == [1.0, 5.4, 5.4, 9.0]
        assert not any(main.is_reliable_audio_alignment(row) for row in recovered[1:3])


def test_bracketed_search_recovers_shifted_kana_reading_with_compatibility_punctuation():
    lyrics, rows = alignment_fixture(
        ["点検開始", "『青い試験紙』：測定", "測定終了"],
        [1.0, 4.0, 32.0],
        missing=(2,),
    )
    segments = [
        acoustic_segment("ｱｵｲｼｹﾝｼ・ｿｸﾃｲ", 15.8),
        acoustic_segment("あおいしけんしそくてい", 38.5),
    ]

    recovered = main.recover_acoustic_alignment(lyrics, rows, segments, 44.0)

    assert recovered[1].start == 15.8
    assert recovered[1].japanese == "『青い試験紙』：測定"
    assert main.is_reliable_audio_alignment(recovered[1])
    assert recovered[0] == rows[0] and recovered[2] == rows[2]


def test_ambiguous_repeated_section_without_a_unique_order_stays_unverified():
    lyrics, rows = alignment_fixture(
        ["点検開始", "青い試験紙", "測定終了"], [1.0, 4.0, 24.0], missing=(2,)
    )
    segments = [acoustic_segment("青い試験紙", 10.4), acoustic_segment("青い試験紙", 19.2)]

    assert main.recover_acoustic_alignment(lyrics, rows, segments, 30.0) == rows


def test_context_bridges_do_not_allow_search_far_from_existing_hint():
    lyrics, rows = alignment_fixture(
        ["点検開始", "青い試験紙", "測定終了"], [1.0, 4.0, 24.0], missing=(2,)
    )
    rows[0] = rows[0].model_copy(update={"source": "whisperx_contextual_timestamp_bridge"})

    assert main.recover_acoustic_alignment(lyrics, rows, [acoustic_segment("青い試験紙", 15.0)], 30.0) == rows


def test_interpolated_word_with_no_observed_score_cannot_recover_a_line():
    lyrics, rows = alignment_fixture(
        ["点検開始", "青い試験紙", "測定終了"], [1.0, 4.0, 24.0], missing=(2,)
    )
    segments = main.convert_whisperx_segments([{
        "text": "青い試験紙", "start": 14.0, "end": 14.3,
        "words": [{"word": "青い試験紙", "start": 14.0, "end": 14.3}],
    }])

    assert main.recover_acoustic_alignment(lyrics, rows, segments, 30.0) == rows


def test_cannot_concatenate_words_across_a_segment_without_acoustic_evidence():
    lyrics, rows = alignment_fixture(
        ["点検開始", "青い試験紙", "測定終了"], [1.0, 4.0, 24.0], missing=(2,)
    )
    missing = main.WhisperSegment(index=2, text="不明", start=10.3, end=10.4)
    segments = [acoustic_segment("青い", 10.0), missing, acoustic_segment("試験紙", 10.4)]

    assert main.recover_acoustic_alignment(lyrics, rows, segments, 30.0) == rows


def test_high_accuracy_rechecks_collisions_against_independent_asr(monkeypatch):
    from learnmore_api import reference_timing

    lyrics, rows = alignment_fixture(
        ["点検開始", "青い試験紙", "青い試験紙", "測定終了"], [1.0, 5.41, 5.414, 16.0]
    )
    request = main.HighAccuracyAlignRequest(
        songUid="fixture", youtubeUrl="https://example.invalid/fixture", lyrics=lyrics
    )
    transcript = main.TranscribeYouTubeResponse(
        songUid=request.songUid, youtubeUrl=request.youtubeUrl, language="ja",
        model="fixture+whisperx-lyrics", durationSeconds=20.0, segments=[],
    )
    transcript._independent_asr = [
        acoustic_segment("青い試験紙", 5.41), acoustic_segment("青い試験紙", 8.65)
    ]
    monkeypatch.setattr(reference_timing, "try_align_reference", lambda *_: None)
    monkeypatch.setattr(main, "transcribe_youtube_for_high_accuracy_sync", lambda *_: transcript)
    monkeypatch.setattr(main, "align_high_accuracy_lyrics_to_whisperx_lyrics", lambda *_: rows)
    settings = main.load_settings().model_copy(update={"qwen_asr_command": []})

    result = main.high_accuracy_align_sync(request, settings)

    assert result.matchedCount == result.totalCount == 4
    assert [row.start for row in result.alignedLines] == [1.0, 5.41, 8.65, 16.0]
    assert [row.japanese for row in result.alignedLines] == [line.japanese for line in lyrics]
