using System.Diagnostics;
using System.Text.Json;
using MemoLite.Core;

internal static class LibraryChecks
{
    private sealed class CountingContext : SynchronizationContext
    {
        public int Posts;
        public override void Post(SendOrPostCallback d, object? state) { Interlocked.Increment(ref Posts); base.Post(d, state); }
    }

    private static readonly DateTime Now = new(2026, 11, 25, 0, 0, 0, DateTimeKind.Utc);

    public static async Task RunAsync(string root, Func<string, Func<Task>, Task> test, Action<bool, string> check)
    {
        string Folder() => Path.Combine(root, "library-" + Guid.NewGuid().ToString("N"));
        Task Sync(Action run) { run(); return Task.CompletedTask; }
        MemoLibraryData Data(params (string Title, string Body)[] memos)
        {
            var data = new MemoLibraryData();
            MemoStore.Keep(data, memos.Select(memo => new MemoDraft(null, memo.Title, memo.Body, null)).ToList(), Now);
            return data;
        }

        // ── 관리 (MemoStore) ──────────────────────────────────────────────
        await test("Keep inserts non-blank drafts as unsorted and skips blank ones", () => Sync(() =>
        {
            var data = new MemoLibraryData();
            var ids = MemoStore.Keep(data, [new(null, "회의 메모", "회의 메모\n내용", null), new(null, "빈 탭", " \n", null)], Now);
            check(data.Memos.Count == 1 && ids[0] != "" && ids[1] == "", "Insert or skip failed");
            var memo = data.Memos[0];
            check(memo.Category == Classifier.Unsorted && memo.CategorySource == CategorySource.None && memo.OrganizedUtc is null, "New memo not unsorted");
        }));
        await test("Keep updates by id, then by path, and only bumps UpdatedUtc on change", () => Sync(() =>
        {
            var data = new MemoLibraryData();
            string file = Path.Combine(root, "강의.txt");
            var ids = MemoStore.Keep(data, [new(null, "a", "a", null), new(null, "강의.txt", "강의", file)], Now);
            MemoStore.Keep(data, [new(ids[0], "a", "a", null)], Now.AddHours(1));
            check(data.Memos[0].UpdatedUtc == Now, "Unchanged memo was bumped");
            MemoStore.Keep(data, [new(ids[0], "a2", "a2", null), new(null, "강의.txt", "강의 2", file.ToUpperInvariant())], Now.AddHours(2));
            check(data.Memos.Count == 2 && data.Memos[0].Body == "a2" && data.Memos[0].UpdatedUtc == Now.AddHours(2), "Id update lost");
            check(data.Memos[1].Body == "강의 2", "Path update lost");
        }));
        await test("Keep never lets two tabs claim one memo and keeps a fallback copy's source", () => Sync(() =>
        {
            string a = Path.Combine(root, "a.txt"), b = Path.Combine(root, "b.txt");
            var data = new MemoLibraryData();
            data.Memos.Add(new MemoRecord("x", "a.txt", "원래", Classifier.Unsorted, CategorySource.None, [], Now, Now, SourcePath: a));
            var ids = MemoStore.Keep(data, [new(null, "a.txt", "다시 연 a", a), new("x", "b.txt", "b 내용", b)], Now);
            check(ids[1] == "x" && ids[0] != "x" && data.Memos.Single(memo => memo.Id == "x").SourcePath == b, "Linked tab lost its memo");
            MemoStore.Keep(data, [new("x", "b.txt", "파일 없이 고침", null)], Now);
            check(data.Memos.Single(memo => memo.Id == "x").SourcePath == b, "Source path was dropped");
        }));
        await test("Trash, restore and purge", () => Sync(() =>
        {
            var data = Data(("메모", "메모"));
            string id = data.Memos[0].Id;
            check(MemoStore.Trash(data, id, Now) && data.Memos[0].IsDeleted, "Trash failed");
            var ids = MemoStore.Keep(data, [new(id, "메모", "메모 수정", null)], Now);
            check(ids[0] != id && data.Memos.Count == 2, "A trashed memo was updated by keep");
            check(MemoStore.Restore(data, id) && !data.Memos[0].IsDeleted, "Restore failed");
            check(!MemoStore.Purge(data, id) && data.Memos.Any(memo => memo.Id == id), "A restored memo was purged");
            check(MemoStore.Trash(data, id, Now) && MemoStore.Purge(data, id) && data.Memos.All(memo => memo.Id != id), "Purge failed");
        }));
        await test("An erased untitled draft keeps its last text; an emptied file does not", () => Sync(() =>
        {
            string file = Path.Combine(root, "빈 파일.txt");
            var data = new MemoLibraryData();
            var ids = MemoStore.Keep(data, [new(null, "메모", "메모 내용", null), new(null, "빈 파일.txt", "파일 내용", file)], Now);
            var again = MemoStore.Keep(data, [new(ids[0], "제목 없음", " \n", null), new(ids[1], "빈 파일.txt", "", file)], Now.AddHours(1));
            check(again.SequenceEqual(ids) && data.Memos[0].Body == "메모 내용" && data.Memos[0].Title == "메모", "Erased draft lost its text");
            check(data.Memos[1].Body == "", "Emptied file was not kept");
        }));
        await test("Library round trips through disk", async () =>
        {
            string folder = Folder();
            check((await MemoStore.LoadAsync(folder)).Memos.Count == 0, "Missing library is not empty");
            await MemoStore.UpdateAsync(folder, data => MemoStore.Keep(data, [new(null, "한글 😀", "한글 😀\r\n둘째 줄", null)], Now));
            var loaded = await MemoStore.LoadAsync(folder);
            check(loaded.Memos.Count == 1 && loaded.Memos[0].Body == "한글 😀\n둘째 줄", "Round trip changed memo");
        });
        await test("Damaged library is reported and never overwritten", async () =>
        {
            string folder = Folder();
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, MemoStore.FileName);
            await File.WriteAllTextAsync(path, "{ broken");
            try { await MemoStore.UpdateAsync(folder, data => data.Memos.Count); throw new Exception("Expected failure"); }
            catch (InvalidDataException) { }
            check(await File.ReadAllTextAsync(path) == "{ broken", "Damaged library was overwritten");
        });
        await test("Library files missing required fields are damaged, not empty", async () =>
        {
            string folder = Folder();
            Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, MemoStore.FileName);
            foreach (string text in new[] { "{}", """{"Version":2,"Memos":[]}""", """{"Memos":[],"Rules":{}}""",
                """{"Version":2,"Rules":{},"Memos":[{"Id":"1","Title":"a","Body":"b","Category":"회의","CategorySource":0,"Reason":[],"UpdatedUtc":"2026-11-25T00:00:00Z"}]}""" })
            {
                await File.WriteAllTextAsync(path, text);
                try { await MemoStore.UpdateAsync(folder, data => data.Memos.Count); throw new Exception("Expected failure: " + text); }
                catch (InvalidDataException) { }
                check(await File.ReadAllTextAsync(path) == text, "Incomplete library was overwritten");
            }
        });
        await test("Only the migrated v1 file is removed, under the v1 app's lock", async () =>
        {
            string folder = Folder();
            Directory.CreateDirectory(folder);
            string legacy = Path.Combine(folder, MemoStore.LegacyFileName);
            string V1(string text) => JsonSerializer.Serialize(new
            { Memos = new[] { new { Id = text, Title = text, Text = text, Category = "할 일", SourcePath = (string?)null, UpdatedUtc = Now } }, Version = 1 });
            await File.WriteAllTextAsync(legacy, V1("옛 메모"));
            Task<MemoLibraryData> load;
            using (new FileStream(legacy + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                load = MemoStore.LoadAsync(folder);
                await Task.Delay(250);
                check(!load.IsCompleted, "Migration ignored the v1 lock");
                await File.WriteAllTextAsync(legacy, V1("잠금 중에 저장한 메모"));
            }
            check((await load).Memos.Single().Body == "잠금 중에 저장한 메모", "Migration missed the v1 app's last save");
            await File.WriteAllTextAsync(legacy, V1("나중에 쓴 메모"));
            await MemoStore.UpdateAsync(folder, data => MemoStore.Keep(data, [new(null, "새 메모", "새 메모", null)], Now));
            check(File.Exists(legacy) && (await File.ReadAllTextAsync(legacy)) == V1("나중에 쓴 메모"), "A later v1 file was deleted");
            check((await MemoStore.LoadAsync(folder)).Memos.Count == 2, "Later v1 file changed the library");
        });
        await test("Library updates leave the caller's thread", async () =>
        {
            var previous = SynchronizationContext.Current;
            var context = new CountingContext();
            SynchronizationContext.SetSynchronizationContext(context);
            Task<bool> update;
            try { update = MemoStore.UpdateAsync(Folder(), _ => Thread.CurrentThread.IsThreadPoolThread && SynchronizationContext.Current is null); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
            check(await update && context.Posts == 0, "Library work returned to the calling context");
        });
        await test("v1 library migrates, keeps a backup, and re-queues retired topics", async () =>
        {
            string folder = Folder();
            Directory.CreateDirectory(folder);
            await File.WriteAllTextAsync(Path.Combine(folder, MemoStore.LegacyFileName), JsonSerializer.Serialize(new
            {
                Memos = new object[]
                {
                    new { Id = "1", Title = "장보기", Text = "[ ] 우유", Category = "할 일", SourcePath = (string?)null, UpdatedUtc = Now },
                    new { Id = "2", Title = "강의", Text = "복습", Category = "공부", SourcePath = (string?)null, UpdatedUtc = Now },
                },
                Version = 1
            }));
            var data = await MemoStore.LoadAsync(folder);
            check(data.Memos.Count == 2, "Memos lost in migration");
            check(data.Memos[0].Category == "할 일" && data.Memos[0].CategorySource == CategorySource.Auto, "Kept topic changed");
            check(data.Memos[1].Category == Classifier.Unsorted && Organizer.NeedsOrganizing(data.Memos[1]), "Retired topic not re-queued");
            check(File.Exists(Path.Combine(folder, MemoStore.LegacyBackupName)) && File.Exists(Path.Combine(folder, MemoStore.FileName)), "Backup or v2 file missing");
            check(!File.Exists(Path.Combine(folder, MemoStore.LegacyFileName)), "v1 file would migrate again");
        });
        await test("Loading waits for a writer's lock", async () =>
        {
            string folder = Folder();
            await MemoStore.UpdateAsync(folder, data => MemoStore.Keep(data, [new(null, "메모", "내용", null)], Now));
            Task<MemoLibraryData> load;
            using (new FileStream(Path.Combine(folder, MemoStore.FileName + ".lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                load = MemoStore.LoadAsync(folder);
                await Task.Delay(250);
                check(!load.IsCompleted, "Read did not wait for the lock");
            }
            check((await load).Memos.Count == 1, "Read after lock release failed");
        });

        // ── 정리 (Classifier, Organizer, LearnedRules) ────────────────────
        await test("Classifier explains its choice and stays unsorted when unsure", () => Sync(() =>
        {
            var meeting = Classifier.Classify("주간 회의", "참석: 김 팀장\n안건: 배포");
            check(meeting.Category == "회의" && meeting.Reason.Count > 0, "Meeting not found");
            check(Classifier.Classify("점심", "김치찌개").Category == Classifier.Unsorted, "Guessed without clues");
            check(Classifier.Classify("메모", "회의 일정").Category == Classifier.Unsorted, "Tie was not unsorted");
            check(Classifier.Classify("오늘", "[ ] 견적서 보내기").Reason.Contains("체크박스"), "Signal reason missing");
        }));
        await test("Organize classifies only new or edited automatic memos", () => Sync(() =>
        {
            var data = Data(("주간 회의", "주간 회의\n안건: 예산"), ("오늘 할 일", "오늘 할 일\n[ ] 보고서"), ("점심", "점심\n냉면"));
            var run = Organizer.Organize(data, Now.AddHours(1));
            check(run.Count == 3 && data.Memos[0].Category == "회의" && data.Memos[1].Category == "할 일", "First run wrong");
            check(data.Memos[2].Category == Classifier.Unsorted && data.Memos[2].CategorySource == CategorySource.None, "Unsure memo marked auto");
            check(Organizer.Organize(data, Now.AddHours(2)).Count == 0, "Unchanged memos re-organized");
            MemoStore.Keep(data, [new(data.Memos[2].Id, "점심", "점심\n금요일 오후 1시 약속", null)], Now.AddHours(3));
            var second = Organizer.Organize(data, Now.AddHours(4));
            check(second.Count == 1 && data.Memos[2].Category == "일정", "Edited memo not re-organized");
        }));
        await test("Undo restores a run but leaves later edits and manual choices", () => Sync(() =>
        {
            var data = Data(("주간 회의", "주간 회의\n안건"), ("오늘 할 일", "[ ] 보고서 제출"), ("약속", "금요일 오후 3시 약속"));
            var run = Organizer.Organize(data, Now.AddHours(1));
            Organizer.SetCategory(data, data.Memos[1].Id, "아이디어", Now.AddHours(2));
            MemoStore.Keep(data, [new(data.Memos[2].Id, "약속", "토요일 오후 3시 약속", null)], Now.AddHours(2));
            check(Organizer.Undo(data, run) == 1, "Undo touched changed memos");
            check(data.Memos[0].Category == Classifier.Unsorted && data.Memos[0].OrganizedUtc is null && Organizer.NeedsOrganizing(data.Memos[0]), "Undo incomplete");
            check(data.Memos[1].Category == "아이디어" && data.Memos[2].Category == "일정", "Undo overwrote later changes");
        }));
        await test("Manual category is kept by later runs", () => Sync(() =>
        {
            var data = Data(("주간 회의", "주간 회의\n안건"));
            Organizer.SetCategory(data, data.Memos[0].Id, "할 일", Now);
            MemoStore.Keep(data, [new(data.Memos[0].Id, "주간 회의", "주간 회의\n안건 추가", null)], Now.AddHours(1));
            Organizer.Organize(data, Now.AddHours(2));
            check(data.Memos[0].Category == "할 일" && data.Memos[0].CategorySource == CategorySource.Manual, "Manual choice overwritten");
        }));
        await test("Corrections are learned and applied to the next memo", () => Sync(() =>
        {
            var data = Data(("주간보고 1", "주간보고 1\n이번 주 진행 상황"), ("주간보고 2", "주간보고 2\n진행 상황"));
            Organizer.Organize(data, Now);
            foreach (var memo in data.Memos.ToList()) Organizer.SetCategory(data, memo.Id, "회의", Now);
            check(data.Rules.ContainsKey("주간보고") && data.Rules["주간보고"]["회의"] == 2, "Word not learned");
            MemoStore.Keep(data, [new(null, "주간보고 3", "주간보고 3\n진행 상황 정리", null)], Now.AddHours(1));
            Organizer.Organize(data, Now.AddHours(2));
            var third = data.Memos[2];
            check(third.Category == "회의" && third.Reason.Any(reason => reason.Contains("내 규칙")), $"Learned rule unused: {third.Category}");
        }));
        await test("Learning strips particles and unlearns the category left behind", () => Sync(() =>
        {
            check(LearnedRules.Words("예산안을 검토 2026 a").SequenceEqual(["예산안", "검토"]), "Word split wrong");
            var rules = new Dictionary<string, Dictionary<string, int>>();
            LearnedRules.Learn(rules, "예산안 검토", Classifier.Unsorted, "회의");
            LearnedRules.Learn(rules, "예산안 검토", "회의", "할 일");
            check(!rules["예산안"].ContainsKey("회의") && rules["예산안"]["할 일"] == 1, "Old category kept its weight");
        }));

        await test("Live classification waits for text and keeps a category until another clearly leads", () => Sync(() =>
        {
            var data = Data(("회의", "회의"), ("주간 운영회의", "주간 운영회의\n참석: 김 팀장\n안건: 배포"));
            string id = data.Memos[1].Id;
            var first = Organizer.AutoClassify(data, null, Now);
            check(data.Memos[0].OrganizedUtc is null, "A two-letter memo was classified");
            check(first.Count == 1 && first[0].From == Classifier.Unsorted && first[0].To == "회의", "First live result wrong");
            MemoStore.Keep(data, [new(id, "주간 운영회의", "주간 운영회의\n참석: 김 팀장\n안건: 배포\n[ ] 보고서 제출", null)], Now.AddMinutes(1));
            check(Organizer.AutoClassify(data, [id], Now.AddMinutes(1)).Count == 0 && data.Memos[1].Category == "회의", "One todo line flipped the category");
            MemoStore.Keep(data, [new(id, "오늘 할 일", "오늘 할 일\n[ ] 보고서 제출\n[ ] 견적 요청 처리", null)], Now.AddMinutes(2));
            var moved = Organizer.AutoClassify(data, [id], Now.AddMinutes(2));
            check(moved.Count == 1 && moved[0].From == "회의" && moved[0].To == "할 일", "A clear lead did not change the category");
        }));
        await test("Live classification is limited to kept memos and never overrides a manual choice", () => Sync(() =>
        {
            var data = Data(("주간 운영회의", "주간 운영회의\n안건: 배포"), ("오늘 할 일", "오늘 할 일\n[ ] 보고서 제출"));
            Organizer.AutoClassify(data, [data.Memos[1].Id], Now);
            check(data.Memos[0].OrganizedUtc is null && data.Memos[1].Category == "할 일", "Other memos were classified");
            Organizer.SetCategory(data, data.Memos[0].Id, Classifier.Unsorted, Now);
            MemoStore.Keep(data, [new(data.Memos[0].Id, "주간 운영회의", "주간 운영회의\n안건: 배포\n결정: 목요일", null)], Now.AddMinutes(1));
            check(Organizer.AutoClassify(data, null, Now.AddMinutes(1)).Count == 0 && data.Memos[0].Category == Classifier.Unsorted, "A chosen 미분류 was overridden");
        }));
        await test("Calendar counts memos on the local day they were created", () => Sync(() =>
        {
            var korea = TimeZoneInfo.CreateCustomTimeZone("test+9", TimeSpan.FromHours(9), "test+9", "test+9");
            var cells = MemoCalendar.Cells(2026, 11);
            check(cells.Count == 42 && cells[0] == new DateOnly(2026, 11, 1) && cells[41] == new DateOnly(2026, 12, 12), "November 2026 grid wrong");
            check(MemoCalendar.Cells(2026, 12)[0] == new DateOnly(2026, 11, 29), "Leading days wrong");
            var data = new MemoLibraryData();
            MemoStore.Keep(data, [new(null, "밤 메모", "밤 메모", null)], new DateTime(2026, 11, 25, 16, 0, 0, DateTimeKind.Utc));
            MemoStore.Keep(data, [new(null, "낮 메모", "낮 메모", null)], new DateTime(2026, 11, 26, 3, 0, 0, DateTimeKind.Utc));
            var day = new DateOnly(2026, 11, 26);
            check(MemoCalendar.CountByDay(data.Memos, korea)[day] == 2, "UTC day used instead of the local day");
            check(MemoCalendar.OnDay(data.Memos, day, korea)[0].Title == "낮 메모", "Day list not latest first");
            MemoStore.Trash(data, data.Memos[0].Id, Now);
            check(MemoCalendar.CountByDay(data.Memos, korea)[day] == 1, "Trash counted");
        }));

        // ── 검색 (MemoSearch) ────────────────────────────────────────────
        await test("Search needs every term, ranks title hits first, and filters by #category", () => Sync(() =>
        {
            var data = Data(("예산 회의", "예산 회의\n결과 공유"), ("메모", "예산 결과 정리"), ("다른 메모", "관계없음"));
            Organizer.Organize(data, Now);
            var hits = MemoSearch.Search(data.Memos, MemoSearch.Parse("예산 결과"));
            check(hits.Count == 2 && hits[0].Memo.Title == "예산 회의", "Ranking wrong");
            var filtered = MemoSearch.Search(data.Memos, MemoSearch.Parse("#회의 예산"));
            check(filtered.Count == 1 && filtered[0].Memo.Category == "회의", "#category filter failed");
            check(MemoSearch.Parse("#할일 보고").Category == "할 일" && MemoSearch.Parse("#없는주제").Terms.Length == 1, "#category parse wrong");
            check(MemoSearch.Search(data.Memos, new SearchQuery([], "회의")).Count == 1, "Category-only listing failed");
            MemoStore.Trash(data, data.Memos[0].Id, Now);
            check(MemoSearch.Search(data.Memos, MemoSearch.Parse("예산")).All(hit => !hit.Memo.IsDeleted), "Trash was searched");
        }));
        await test("Highlights cover every term occurrence and merge overlaps", () => Sync(() =>
        {
            var ranges = MemoSearch.Highlights("Test test 테스트", ["test", "est"]);
            check(ranges.SequenceEqual([(0, 4), (5, 4)]), $"Ranges wrong: {string.Join(",", ranges)}");
            const string body = "first line\nMemoLite 검색 TEST";
            var hit = MemoSearch.Match("메모", body, MemoSearch.Terms("test"))!;
            check(!hit.InTitle && hit.TextIndex == body.IndexOf("TEST") && hit.Highlights.Count == 1, "Body match wrong");
        }));
        await test("Snippets stay on one line and keep surrogate pairs", () => Sync(() =>
        {
            string text = new string('가', 40) + "\n😀😀 찾는 말 " + new string('나', 80);
            string snippet = MemoSearch.Snippet(text, text.IndexOf("찾는"));
            check(snippet.StartsWith('…') && snippet.EndsWith('…') && !snippet.Contains('\n'), "Snippet shape");
            check(MemoSearch.Preview("회의 메모", "회의 메모\n본문 내용") == "본문 내용", "Preview repeated the title");
        }));

        // ── 측정: 분류 정확도와 검색 성능 ────────────────────────────────
        await test("Classification accuracy on labeled office memos is at least 80%", () => Sync(() =>
        {
            string path = Path.Combine(AppContext.BaseDirectory, "data", "labeled-memos.json");
            var samples = JsonSerializer.Deserialize<List<LabeledMemo>>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            int correct = 0;
            var confusion = new Dictionary<(string Expected, string Actual), int>();
            var misses = new List<string>();
            foreach (var sample in samples)
            {
                string actual = Classifier.Classify(sample.Title, sample.Body).Category;
                if (actual == sample.Expected) correct++; else misses.Add($"{sample.Title}: {sample.Expected} → {actual}");
                confusion[(sample.Expected, actual)] = confusion.GetValueOrDefault((sample.Expected, actual)) + 1;
            }
            double accuracy = 100.0 * correct / samples.Count;
            Console.WriteLine($"  분류 정확도: {correct}/{samples.Count} = {accuracy:F1}%");
            Console.WriteLine("  혼동표 (행: 정답, 열: 결과) " + string.Join(" | ", Classifier.AllCategories));
            foreach (string expected in Classifier.AllCategories)
                Console.WriteLine($"  {expected,-5} " + string.Join(" | ", Classifier.AllCategories.Select(actual => confusion.GetValueOrDefault((expected, actual)).ToString().PadLeft(3))));
            foreach (string miss in misses) Console.WriteLine("  오분류: " + miss);
            check(samples.Count >= 50 && accuracy >= 80, $"Accuracy {accuracy:F1}% below 80%");
        }));
        await test("Search over 500 memos finishes within 1 second (N-002)", () => Sync(() =>
        {
            foreach (int size in new[] { 500, 5000 })
            {
                var memos = Enumerable.Range(0, size).Select(i => new MemoRecord($"{i}", $"메모 {i}",
                    $"메모 {i}\n{(i % 7 == 0 ? "예산 회의 결과" : "일반 업무 기록")} " + new string('가', 400),
                    Classifier.Unsorted, CategorySource.None, [], Now, Now.AddMinutes(i))).ToList();
                var query = MemoSearch.Parse("예산 결과");
                MemoSearch.Search(memos, query);
                var watch = Stopwatch.StartNew();
                var hits = MemoSearch.Search(memos, query);
                watch.Stop();
                Console.WriteLine($"  검색 {size}개: {watch.Elapsed.TotalMilliseconds:F1} ms, 결과 {hits.Count}개");
                if (size == 500) check(watch.Elapsed.TotalSeconds < 1, "Search of 500 memos took over 1 second");
            }
        }));
    }

    private sealed record LabeledMemo(string Title, string Body, string Expected);
}
