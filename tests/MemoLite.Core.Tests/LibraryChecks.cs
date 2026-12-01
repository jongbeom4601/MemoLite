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
            check(Classifier.Classify("오늘", "[ ] 견적서 보내기").Reason[0].Contains("체크박스"), "Signal reason missing");
        }));
        await test("A memo gets every label that fits, and none when nothing does", () => Sync(() =>
        {
            var all = Classifier.Classify("주간회의", "주간회의에서 팀장이 결제 장애 원인 정리해 달라고 함");
            check(all.Labels.ToHashSet().SetEquals(["회의", "할 일", "장애 대응"]) && all.Reason.Count == 3, $"Labels: {string.Join(", ", all.Labels)}");
            check(Classifier.Classify("목요일 주간회의", "목요일 14:00 2층 회의실").Labels.SequenceEqual(["일정"]), "An appointment was labeled as minutes");
            check(Classifier.Classify("장애 대응 매뉴얼", "위키 운영팀 메뉴에 있음").Labels.Count == 0, "A reference was labeled");
            check(Classifier.Classify("생각", "메모를 음성으로 남기면 좋겠다").Labels.Count == 0, "An idea was labeled");
        }));
        await test("Labels are stored with the memo and an earlier version's choice still counts", async () =>
        {
            string folder = Folder();
            await MemoStore.UpdateAsync(folder, data =>
            {
                MemoStore.Keep(data, [new(null, "회의", "회의 메모", null)], Now);
                return Organizer.SetLabels(data, data.Memos[0].Id, ["할 일", "회의"], Now);
            });
            var memo = (await MemoStore.LoadAsync(folder)).Memos[0];
            check(memo.AllLabels.SequenceEqual(["회의", "할 일"]) && memo.Has("할 일") && !memo.Has(Classifier.Unsorted), "Labels lost");
            check((memo with { Category = "일정" }).AllLabels.SequenceEqual(["일정"]), "A category changed by an earlier version was ignored");
            check((memo with { Category = Classifier.Unsorted }).AllLabels.Count == 0, "Unsorted by an earlier version was ignored");
            var old = memo with { Category = "아이디어", Labels = null, CategorySource = CategorySource.Auto, OrganizedUtc = Now };
            check(Organizer.NeedsOrganizing(old) && !Organizer.NeedsOrganizing(old with { CategorySource = CategorySource.Manual }), "Old automatic memos are not relabeled, or manual ones are");
        });
        await test("One label changes alone, undo restores the primary one, and unlabeled memos can be fixed", () => Sync(() =>
        {
            var data = Data(("메모", "메모 내용입니다"));
            string id = data.Memos[0].Id;
            MemoRecord Memo() => data.Memos[0];
            Organizer.SetLabels(data, id, ["회의", "할 일"], Now);
            Organizer.SetLabel(data, id, "일정", true, Now);
            Organizer.SetLabel(data, id, "일정", true, Now);
            check(Memo().AllLabels.SequenceEqual(["회의", "할 일", "일정"]), "Adding a label changed the others");
            Organizer.SetLabel(data, id, "회의", false, Now);
            check(Memo().AllLabels.SequenceEqual(["할 일", "일정"]), "Removing a label changed the others");
            check(!Organizer.SetLabel(data, id, "없는 분류", true, Now) && !Organizer.SetLabel(data, "없는 메모", "회의", true, Now), "Unknown label or memo accepted");
            Organizer.SetLabels(data, id, ["회의", "할 일"], Now, keepOrder: true);
            check(Memo().Category == "회의" && Memo().AllLabels.SequenceEqual(["회의", "할 일"]), "Undo did not restore the primary label");
            data.Memos[0] = Memo().WithLabels([]) with { CategorySource = CategorySource.None };
            check(Organizer.SetLabels(data, id, [], Now) && Memo().CategorySource == CategorySource.Manual && !Organizer.NeedsOrganizing(Memo() with { UpdatedUtc = Now.AddDays(1) }),
                "An unlabeled memo could not be fixed");
        }));
        await test("A short memo labeled by an earlier version is judged again", () => Sync(() =>
        {
            var data = Data(("업무 개선", "업무 개선"), ("회의", "회의"), ("생각", "생각"));
            data.Memos[0] = data.Memos[0] with { Category = "아이디어", CategorySource = CategorySource.Auto, OrganizedUtc = Now };
            data.Memos[2] = data.Memos[2] with { Category = "아이디어", CategorySource = CategorySource.Manual, OrganizedUtc = Now };
            Organizer.AutoClassify(data, null, Now);
            check(!data.Memos[0].Has("아이디어") && data.Memos[0].Labels is not null, "A retired automatic label was kept");
            check(data.Memos[1].OrganizedUtc is null, "A new short memo was classified");
            check(data.Memos[2].Has("아이디어"), "A chosen retired label was removed");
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
            Organizer.SetLabels(data, data.Memos[1].Id, ["회의"], Now.AddHours(2));
            MemoStore.Keep(data, [new(data.Memos[2].Id, "약속", "토요일 오후 3시 약속", null)], Now.AddHours(2));
            check(Organizer.Undo(data, run) == 1, "Undo touched changed memos");
            check(data.Memos[0].Category == Classifier.Unsorted && data.Memos[0].OrganizedUtc is null && Organizer.NeedsOrganizing(data.Memos[0]), "Undo incomplete");
            check(data.Memos[1].Category == "회의" && data.Memos[2].Category == "일정", "Undo overwrote later changes");
        }));
        await test("Manual category is kept by later runs", () => Sync(() =>
        {
            var data = Data(("주간 회의", "주간 회의\n안건"));
            Organizer.SetLabels(data, data.Memos[0].Id, ["할 일"], Now);
            MemoStore.Keep(data, [new(data.Memos[0].Id, "주간 회의", "주간 회의\n안건 추가", null)], Now.AddHours(1));
            Organizer.Organize(data, Now.AddHours(2));
            check(data.Memos[0].Category == "할 일" && data.Memos[0].CategorySource == CategorySource.Manual, "Manual choice overwritten");
        }));
        await test("Corrections are learned and applied to the next memo", () => Sync(() =>
        {
            check(!Classifier.Classify("품의서 3", "품의서 3\n새 모니터").Labels.Contains("할 일"), "Already labeled without learning");
            var data = Data(("품의서 1", "품의서 1\n모니터 두 대"), ("품의서 2", "품의서 2\n의자"));
            Organizer.Organize(data, Now);
            foreach (var memo in data.Memos.ToList()) Organizer.SetLabels(data, memo.Id, ["할 일"], Now);
            check(data.Rules["품의서"]["할 일"] == 2, "Word not learned");
            MemoStore.Keep(data, [new(null, "품의서 3", "품의서 3\n새 모니터", null)], Now.AddHours(1));
            Organizer.Organize(data, Now.AddHours(2));
            var third = data.Memos[2];
            check(third.Category == "할 일" && third.Reason.Any(reason => reason.Contains("내 규칙")), $"Learned rule unused: {third.Category}");
        }));
        await test("Learning strips particles and unlearns the category left behind", () => Sync(() =>
        {
            check(LearnedRules.Words("예산안을 검토 2026 a").SequenceEqual(["예산안", "검토"]), "Word split wrong");
            var rules = new Dictionary<string, Dictionary<string, int>>();
            LearnedRules.Learn(rules, "예산안 검토", ["회의"], []);
            LearnedRules.Learn(rules, "예산안 검토", ["할 일"], ["회의"]);
            check(!rules["예산안"].ContainsKey("회의") && rules["예산안"]["할 일"] == 1, "Old label kept its weight");
            LearnedRules.Learn(rules, "예산안 검토", [], ["회의"]);
            check(rules["예산안"]["회의"] == -1, "A removed label is not learned against");
            rules.Clear();
            for (int i = 0; i < 3; i++) LearnedRules.Learn(rules, "주간회의", [], ["회의"]);
            check(Classifier.Classify("주간회의", "진행 상황 공유").Labels.Contains("회의") &&
                !Classifier.Classify("주간회의", "진행 상황 공유", rules).Labels.Contains("회의"), "Learned removal has no effect");
        }));

        await test("Live classification waits for text and keeps a category until another clearly leads", () => Sync(() =>
        {
            var data = Data(("회의", "회의"), ("주간 운영회의", "주간 운영회의\n참석: 김 팀장\n안건: 배포"));
            string id = data.Memos[1].Id;
            var first = Organizer.AutoClassify(data, null, Now);
            check(data.Memos[0].OrganizedUtc is null, "A two-letter memo was classified");
            check(first.Count == 1 && first[0].From.Count == 0 && first[0].To.SequenceEqual(["회의"]), "First live result wrong");
            MemoStore.Keep(data, [new(id, "주간 운영회의", "주간 운영회의\n참석: 김 팀장\n안건: 배포\n[ ] 보고서 제출", null)], Now.AddMinutes(1));
            check(Organizer.AutoClassify(data, [id], Now.AddMinutes(1)).Count <= 1 && data.Memos[1].Category == "회의", "One todo line replaced the primary label");
            MemoStore.Keep(data, [new(id, "오늘 할 일", "오늘 할 일\n[ ] 보고서 제출\n[ ] 견적 요청 처리", null)], Now.AddMinutes(2));
            var moved = Organizer.AutoClassify(data, [id], Now.AddMinutes(2));
            check(moved.Count == 1 && moved[0].From.Contains("회의") && moved[0].To.SequenceEqual(["할 일"]), "Rewritten text kept its old label");
        }));
        await test("Live classification is limited to kept memos and never overrides a manual choice", () => Sync(() =>
        {
            var data = Data(("주간 운영회의", "주간 운영회의\n안건: 배포"), ("오늘 할 일", "오늘 할 일\n[ ] 보고서 제출"));
            Organizer.AutoClassify(data, [data.Memos[1].Id], Now);
            check(data.Memos[0].OrganizedUtc is null && data.Memos[1].Category == "할 일", "Other memos were classified");
            Organizer.SetLabels(data, data.Memos[0].Id, [], Now);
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
            Organizer.SetLabels(data, data.Memos[0].Id, ["할 일", "회의"], Now);
            var hits = MemoSearch.Search(data.Memos, MemoSearch.Parse("예산 결과"));
            check(hits.Count == 2 && hits[0].Memo.Title == "예산 회의", "Ranking wrong");
            var filtered = MemoSearch.Search(data.Memos, MemoSearch.Parse("#회의 예산"));
            check(filtered.Count == 1 && filtered[0].Memo.Has("회의"), "#category filter failed");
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
        await test("The shipped label model is what its training data produces", () => Sync(() =>
        {
            string folder = Path.Combine(AppContext.BaseDirectory, "label-training");
            check(LabelTrainer.Train(folder).ToJson() == LabelModel.BuiltInJson(), "Run tools/MemoLite.TrainLabels after changing the data or the features");
            check(LabelModel.BuiltIn.Data.Labels.SequenceEqual(Classifier.Categories), "Model labels differ from the categories");
            var seen = new HashSet<string>();
            foreach (string name in new[] { "train", "train-varied", "tune", "test" })
                foreach (var memo in LabelTrainer.Read(folder, name))
                {
                    check(seen.Add(string.Concat((memo.Title + memo.Body).Where(c => !char.IsWhiteSpace(c)))), $"{name} repeats a memo: {memo.Title}");
                    check(memo.Labels.All(Classifier.Categories.Contains), $"{name} has an unknown label: {memo.Title}");
                }
        }));
        await test("Labels on 60 unseen memos: at least 90% right, 75% found", () => Sync(() =>
        {
            var memos = LabelTrainer.Read(Path.Combine(AppContext.BaseDirectory, "label-training"), "test");
            var report = LabelTrainer.Evaluate(memos, memo => Classifier.Classify(memo.Title, memo.Title + "\n" + memo.Body).Labels);
            LabelTrainer.Print("최종 검증용 메모", report);
            check(memos.Count >= 60 && report.Precision >= 0.9 && report.Recall >= 0.75, "Label quality below target");
        }));
        await test("The main label of 50 older office memos is at least 80% right", () => Sync(() =>
        {
            string path = Path.Combine(AppContext.BaseDirectory, "data", "labeled-memos.json");
            var samples = JsonSerializer.Deserialize<List<SingleLabelMemo>>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            int correct = 0;
            foreach (var sample in samples)
            {
                // These memos have one answer each; ideas are no longer a label.
                string expected = Classifier.Categories.Contains(sample.Expected) ? sample.Expected : Classifier.Unsorted;
                var result = Classifier.Classify(sample.Title, sample.Body);
                if (result.Category == expected) correct++;
                else Console.WriteLine($"  다른 결과: {sample.Title}: {sample.Expected} → {(result.Labels.Count == 0 ? Classifier.Unsorted : string.Join(", ", result.Labels))}");
            }
            Console.WriteLine($"  기존 메모 50개의 대표 분류: {correct}/{samples.Count} = {100.0 * correct / samples.Count:F1}%");
            check(samples.Count >= 50 && correct >= samples.Count * 0.8, "Accuracy below 80%");
        }));
        await test("Labeling a memo takes under 5 ms", () => Sync(() =>
        {
            string body = string.Concat(Enumerable.Repeat("참석: 운영팀\n결제 장애 원인 공유, 금요일 오후 2시 재점검. 보고서 작성해서 제출하기\n", 20));
            Classifier.Classify("주간회의", body);
            var watch = Stopwatch.StartNew();
            for (int i = 0; i < 200; i++) Classifier.Classify("주간회의", body);
            double each = watch.Elapsed.TotalMilliseconds / 200;
            Console.WriteLine($"  메모 {body.Length:N0}자 분류: {each:F2} ms");
            check(each < 5, "Labeling is too slow");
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

    private sealed record SingleLabelMemo(string Title, string Body, string Expected);
}
