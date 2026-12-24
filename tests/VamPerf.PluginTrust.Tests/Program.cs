using System;
using System.Collections.Generic;
using VamPerf.PluginTrust;

// Tiny test runner (no packages): each test throws on failure; exit code = number of failures.
internal static class Program
{
    private static readonly List<KeyValuePair<string, Action>> Tests = new List<KeyValuePair<string, Action>>();
    private static void Test(string name, Action body) { Tests.Add(new KeyValuePair<string, Action>(name, body)); }
    private static void Eq(object expected, object actual, string what)
    {
        if (!Equals(expected, actual)) throw new Exception(what + ": expected " + expected + ", got " + actual);
    }

    private const string VamPrompt = "Allow load of plugins from addon AcidBubbles.Timeline.249? (you should only allow if you trust the source of this plugin)";

    private static int Main()
    {
        Test("Prompt_ParsedOnlyForVaMsPluginPrompt", () =>
        {
            Eq("AcidBubbles.Timeline.249", TrustQueue<int>.UidFromPrompt(VamPrompt), "uid");
            Eq(null, TrustQueue<int>.UidFromPrompt("Delete this file? (cannot be undone)"), "other prompt");
            Eq(null, TrustQueue<int>.UidFromPrompt(null), "null");
        });
        Test("Requests_WaitForOneDecision", () =>
        {
            var q = new TrustQueue<int>();
            Eq(TrustAction.Ask, q.OnRequest("A.a.1", 1), "first");
            Eq(TrustAction.Ask, q.OnRequest("A.a.1", 2), "same package, second plugin");
            Eq(TrustAction.Ask, q.OnRequest("B.b.2", 3), "other package");
            Eq(3, q.Pending.Count, "pending");
            Eq(2, q.PendingPackages.Count, "distinct packages");
            string[] shown; int token = q.Publish(out shown);
            Eq(2, shown.Length, "shown");
            var done = q.Decide(TrustAction.AllowOnce, token);
            Eq(3, done.Count, "all answered"); Eq(TrustAction.AllowOnce, done[2].Value, "action"); Eq(0, q.Pending.Count, "none left");
        });
        // a decision ends with its load, and never covers a package the user did not see
        Test("Decision_SamePackageLaterInTheLoad_GetsTheAnswer", () =>
        {
            var q = new TrustQueue<int>(); q.NewLoad(); string[] sh;
            q.OnRequest("A.a.1", 1); q.Decide(TrustAction.AllowAlways, q.Publish(out sh));
            Eq(TrustAction.AllowAlways, q.OnRequest("A.a.1", 2), "A's second plugin (A was shown)");
        });
        Test("Decision_NewPackageLaterInTheLoad_IsAskedAgain", () =>
        {
            var q = new TrustQueue<int>(); q.NewLoad(); string[] sh;
            q.OnRequest("A.a.1", 1); q.Decide(TrustAction.AllowAlways, q.Publish(out sh));
            Eq(TrustAction.Ask, q.OnRequest("B.b.1", 2), "B was never shown: no Always for it");
            var q2 = new TrustQueue<int>(); q2.NewLoad();
            q2.OnRequest("A.a.1", 1); q2.Decide(TrustAction.AllowOnce, q2.Publish(out sh));
            Eq(TrustAction.Ask, q2.OnRequest("B.b.1", 2), "B was never shown: not even once");
        });
        Test("Decision_DenyAndChoose_CarryToNewPackagesOfTheLoad_DenyOnlyOnce", () =>
        {
            var q = new TrustQueue<int>(); q.NewLoad(); string[] sh;
            q.OnRequest("A.a.1", 1); q.Decide(TrustAction.DenyAlways, q.Publish(out sh));
            Eq(TrustAction.DenyOnce, q.OnRequest("B.b.1", 2), "unseen package: denied this time only");
            var q2 = new TrustQueue<int>(); q2.NewLoad();
            q2.OnRequest("A.a.1", 1); q2.Decide(TrustAction.ToVaM, q2.Publish(out sh));
            Eq(TrustAction.ToVaM, q2.OnRequest("C.c.1", 3), "Choose each: VaM asks for the rest of the load too");
        });
        Test("Decision_EndsWhenTheLoadEnds", () =>
        {
            var q = new TrustQueue<int>(); q.NewLoad(); string[] sh;
            q.OnRequest("A.a.1", 1); q.Decide(TrustAction.DenyAlways, q.Publish(out sh));
            q.LoadEnded();
            Eq(TrustAction.Ask, q.OnRequest("A.a.1", 2), "a plugin added by hand after the load asks again");
            q.NewLoad();
            Eq(TrustAction.Ask, q.OnRequest("C.c.1", 3), "next load asks again");
        });
        Test("Decision_OutsideALoad_CarriesNothing", () =>
        {
            var q = new TrustQueue<int>(); string[] sh;
            q.OnRequest("A.a.1", 1); q.Decide(TrustAction.AllowOnce, q.Publish(out sh));
            Eq(TrustAction.Ask, q.OnRequest("A.a.1", 2), "same package again, no load running");
        });
        // an answer is bound to the list the user saw
        Test("Answer_CoversOnlyTheListShown", () =>
        {
            var q = new TrustQueue<int>(); string[] sh;
            q.OnRequest("A.a.1", 1);
            int t1 = q.Publish(out sh);
            q.OnRequest("B.b.1", 2); q.OnRequest("C.c.1", 3); // arrive while the user looks at {A}
            var done = q.Decide(TrustAction.AllowAlways, t1);
            Eq(1, done.Count, "only A"); Eq(1, done[0].Key, "A's request");
            Eq(2, q.Pending.Count, "B and C still wait");
            int t2 = q.Publish(out sh);
            Eq(true, t2 != t1, "new list, new token"); Eq("B.b.1,C.c.1", string.Join(",", sh), "B and C shown next");
        });
        Test("Answer_UnknownToken_DecidesNothing", () =>
        {
            var q = new TrustQueue<int>(); string[] sh;
            q.OnRequest("A.a.1", 1); int t = q.Publish(out sh);
            Eq(0, q.Decide(TrustAction.AllowAlways, t + 5).Count, "unknown token");
            Eq(1, q.Pending.Count, "A still waits");
        });
        Test("Answer_SameListKeepsItsToken", () =>
        {
            var q = new TrustQueue<int>(); string[] sh;
            q.OnRequest("A.a.1", 1); int t1 = q.Publish(out sh);
            q.OnRequest("A.a.1", 2);
            Eq(t1, q.Publish(out sh), "a second plugin of a shown package does not change the list");
        });
        Test("Shown_IsCappedAndOnlyTheShownAreDecided", () =>
        {
            var q = new TrustQueue<int>(); string[] sh;
            for (int i = 0; i < TrustQueue<int>.MaxShown + 2; i++) q.OnRequest("P.p." + i, i);
            int t = q.Publish(out sh);
            Eq(TrustQueue<int>.MaxShown, sh.Length, "capped");
            Eq(TrustQueue<int>.MaxShown, q.Decide(TrustAction.AllowAlways, t).Count, "only the shown ones");
            Eq(2, q.Pending.Count, "the rest waits for the next list");
        });
        Test("Answer_ParsedStrictly", () =>
        {
            TrustAction a; int t;
            Eq(true, TrustQueue<int>.TryParseAnswer("AllowAlways@3", out a, out t), "valid"); Eq(TrustAction.AllowAlways, a, "action"); Eq(3, t, "token");
            Eq("DenyOnce@12", TrustQueue<int>.FormatAnswer(TrustAction.DenyOnce, 12), "format");
            Eq(false, TrustQueue<int>.TryParseAnswer("7@3", out a, out t), "number as action");
            Eq(false, TrustQueue<int>.TryParseAnswer("Ask@3", out a, out t), "Ask");
            Eq(false, TrustQueue<int>.TryParseAnswer("AllowOnce", out a, out t), "no token");
            Eq(false, TrustQueue<int>.TryParseAnswer("allowalways@3", out a, out t), "other case");
            Eq(false, TrustQueue<int>.TryParseAnswer("AllowOnce@x", out a, out t), "bad token");
            Eq(false, TrustQueue<int>.TryParseAnswer(null, out a, out t), "null");
        });
        Test("Choose_HandsEveryPackageToVaM", () =>
        {
            var q = new TrustQueue<int>(); string[] sh;
            q.OnRequest("A.a.1", 1); q.OnRequest("B.b.1", 2);
            var done = q.Decide(TrustAction.ToVaM, q.Publish(out sh));
            Eq(TrustAction.ToVaM, done[0].Value, "first"); Eq(TrustAction.ToVaM, done[1].Value, "second");
        });
        Test("HandAllToVaM_AndWithdraw", () =>
        {
            var q = new TrustQueue<int>();
            q.OnRequest("A.a.1", 1); q.OnRequest("B.b.1", 2); q.OnRequest("C.c.1", 3);
            Eq(true, q.Withdraw(2), "withdrawn"); Eq(false, q.Withdraw(9), "not there");
            var done = q.HandAllToVaM();
            Eq(2, done.Count, "the other two"); Eq(TrustAction.ToVaM, done[1].Value, "to VaM"); Eq(0, q.Pending.Count, "none left");
        });
        Test("AutoAccept_AllowsOnceOnly_NeverRemembers", () =>
        {
            var q = new TrustQueue<int> { AutoAcceptAll = true }; q.NewLoad();
            Eq(TrustAction.AllowOnce, q.OnRequest("A.a.1", 1), "auto");
            Eq(0, q.Pending.Count, "nothing waits");
            q.AutoAcceptAll = false;
            Eq(TrustAction.Ask, q.OnRequest("A.a.1", 2), "nothing carried after switching it off");
        });
        Test("Decide_AskIsNotADecision", () =>
        {
            var q = new TrustQueue<int>(); string[] sh;
            q.OnRequest("A.a.1", 1); int t = q.Publish(out sh);
            bool threw = false; try { q.Decide(TrustAction.Ask, t); } catch (ArgumentException) { threw = true; }
            Eq(true, threw, "Ask refused"); Eq(1, q.Pending.Count, "still pending");
        });
        // a load whose end is never seen (VaM's load died, isLoading stuck) ends its carry by time
        Test("Decision_CarryEndsAfterMaxLoadSeconds", () =>
        {
            var q = new TrustQueue<int> { MaxLoadSeconds = 300 }; q.NewLoad(10); string[] sh;
            q.OnRequest("A.a.1", 1, 12); q.Decide(TrustAction.DenyAlways, q.Publish(out sh));
            Eq(TrustAction.DenyOnce, q.OnRequest("B.b.1", 2, 100), "inside the load");
            Eq(TrustAction.Ask, q.OnRequest("C.c.1", 3, 400), "past the limit: asked");
            Eq(TrustAction.Ask, q.OnRequest("A.a.1", 4, 401), "the answered package too");
        });
        // a click answers the list that has been on screen long enough, not one that changed under the pointer
        Test("ShownList_ClickAnswersTheListThatWasOnScreen", () =>
        {
            var s = new ShownList();
            s.Show(1, 10, 0.0);
            Eq(-1, s.ForClick(10, 0.2), "first list, just shown: no answer yet");
            s.Show(1, 11, 0.02);                      // the next frame: it is drawn now
            Eq(1, s.ForClick(12, 0.6), "first list, 2 frames + 0.5 s");
            s.Show(2, 20, 5.0);                       // B arrived during a frozen frame: the panel changed
            Eq(1, s.ForClick(21, 5.1), "the click was aimed at the list that was on screen");
            s.Show(2, 21, 5.05);
            Eq(1, s.ForClick(22, 5.3), "two frames but under 0.5 s: still the old list");
            Eq(2, s.ForClick(22, 5.6), "new list on screen long enough");
            s.Show(2, 30, 9.0);
            Eq(2, s.ForClick(30, 9.0), "the same list again changes nothing");
        });
        // a click never answers a list the user has not seen
        Test("ShownList_ClosedPanel_NextListNeedsItsOwnTimeOnScreen", () =>
        {
            var q = new TrustQueue<int>(); var s = new ShownList(); string[] sh;
            q.NewLoad(); q.OnRequest("A.a.1", 1); int t = q.Publish(out sh); s.Show(t, 10, 0.0); s.Show(t, 11, 0.02);
            Eq(1, q.Decide(TrustAction.DenyOnce, s.ForClick(60, 5.0)).Count, "load 1: A denied");
            s.Clear(); q.LoadEnded();
            q.NewLoad(); q.OnRequest("A.a.1", 2); t = q.Publish(out sh); s.Show(t, 900, 60.0); s.Show(t, 901, 60.02);
            Eq(-1, s.ForClick(902, 60.1), "load 2: just shown, ignored");
            Eq(1, q.Decide(TrustAction.AllowOnce, s.ForClick(930, 60.6)).Count, "on screen long enough: answered");
        });
        Test("ShownList_ListsReplacedBeforeTheyWereSeen_AreNeverAnswered", () =>
        {
            var s = new ShownList();
            s.Show(1, 10, 0.0); s.Show(2, 10, 0.1); s.Show(3, 10, 0.2); // A, A+B, A+B+C asked in one frozen frame
            Eq(-1, s.ForClick(11, 0.3), "no list was on screen before");
            s.Show(3, 11, 0.3);
            Eq(3, s.ForClick(40, 0.9), "the list on screen");
            s.Show(4, 50, 2.0); s.Show(5, 50, 2.1);
            Eq(3, s.ForClick(51, 2.2), "list 4 was never seen: the click was aimed at list 3");
        });
        Test("ShownList_AFreezeBeforeTheListIsDrawnDoesNotCount", () =>
        {
            var s = new ShownList();
            s.Show(1, 10, 0.0); s.Show(1, 11, 4.0);   // asked at the start of a 4 s frame: drawn at its end
            Eq(-1, s.ForClick(12, 4.02), "seen for 20 ms");
            Eq(1, s.ForClick(40, 4.5), "seen for 0.5 s");
        });
        Test("Answer_AnAnsweredListIsUsedUp", () =>
        {
            var q = new TrustQueue<int>(); string[] sh;
            q.OnRequest("A.a.1", 1); int t = q.Publish(out sh);
            q.Decide(TrustAction.DenyOnce, t);
            q.OnRequest("A.a.1", 2); // asked again after the answer
            Eq(0, q.Decide(TrustAction.AllowAlways, t).Count, "a second click on the answered list");
            Eq(true, q.Publish(out sh) != t, "a new question is a new list");
        });
        // a click right after an answered list was replaced must not go to the answered one again
        Test("ShownList_AnAnsweredListIsNeverTheOneBefore", () =>
        {
            var s = new ShownList();
            s.Show(1, 10, 0.0); s.Show(1, 11, 0.02);
            s.Answered(s.ForClick(60, 1.0));                            // list 1 answered
            s.Show(2, 100, 5.0); s.Show(2, 101, 5.02);
            Eq(-1, s.ForClick(103, 5.1), "list 2 just shown: ignored, not sent to list 1");
            Eq(2, s.ForClick(130, 5.6), "list 2 on screen long enough");
            s.Show(3, 200, 9.0); s.Show(3, 201, 9.02);
            Eq(2, s.ForClick(203, 9.1), "aimed at list 2"); s.Answered(2);
            Eq(-1, s.ForClick(204, 9.2), "list 2 is answered now"); Eq(3, s.ForClick(240, 9.6), "list 3 still waits");
            s.Answered(3); s.Show(3, 241, 9.7); s.Show(3, 242, 9.72);   // the same list again (its answer got lost)
            Eq(-1, s.ForClick(244, 9.8), "shown again"); Eq(3, s.ForClick(300, 10.3), "can be answered again");
        });
        // names that do not fit on the panel are not part of the list, so an answer never covers them
        Test("Shown_FewerWhenTheyDoNotFit_IsItsOwnList", () =>
        {
            var q = new TrustQueue<int>(); string[] sh;
            for (int i = 0; i < 6; i++) q.OnRequest("P.p." + i, i);
            int t = q.Publish(out sh); Eq(6, sh.Length, "all six");
            q.Fits = 4;
            int t2 = q.Publish(out sh); Eq(4, sh.Length, "four fit"); Eq(true, t2 != t, "a new list");
            Eq(4, q.Decide(TrustAction.AllowAlways, t2).Count, "only the four on the panel"); Eq(2, q.Pending.Count, "the other two are asked next");
        });
        // VaM hands "always" on to a newer version of a trusted package: Undo takes that back too
        Test("Undo_RecordedPackagesAndTheirNewerVersions", () =>
        {
            var rec = new[] { "A.a.3", "B.b.2", "=B.b.5", "C.c.x" };
            Eq(true, TrustRecord.Undoes(rec, "A.a.3"), "recorded");
            Eq(true, TrustRecord.Undoes(rec, "A.a.12"), "newer version (also when A.a.3 is no longer installed)");
            Eq(false, TrustRecord.Undoes(rec, "A.a.2"), "older version: not ours");
            Eq(false, TrustRecord.Undoes(rec, "A.ab.4"), "another package"); Eq(false, TrustRecord.Undoes(rec, "D.d.1"), "never recorded");
            Eq(false, TrustRecord.Undoes(rec, "B.b.5"), "trusted before 'Trust all'"); Eq(true, TrustRecord.Undoes(rec, "B.b.6"), "newer than both");
            Eq(true, TrustRecord.Undoes(rec, "C.c.x"), "no version number: itself only"); Eq(false, TrustRecord.Undoes(rec, "C.c.4"), "nothing guessed");
        });
        // the test hooks never answer with a remembered ("Always") action
        Test("TestHook_RefusesRememberedActions", () =>
        {
            Eq(true, TrustQueue<int>.AllowedForTestHook(TrustAction.AllowOnce), "AllowOnce");
            Eq(true, TrustQueue<int>.AllowedForTestHook(TrustAction.DenyOnce), "DenyOnce");
            Eq(true, TrustQueue<int>.AllowedForTestHook(TrustAction.ToVaM), "ToVaM");
            Eq(false, TrustQueue<int>.AllowedForTestHook(TrustAction.AllowAlways), "AllowAlways");
            Eq(false, TrustQueue<int>.AllowedForTestHook(TrustAction.DenyAlways), "DenyAlways");
        });

        int failed = 0;
        foreach (var t in Tests)
        {
            try { t.Value(); Console.WriteLine("PASS " + t.Key); }
            catch (Exception e) { failed++; Console.WriteLine("FAIL " + t.Key + ": " + e.Message); }
        }
        Console.WriteLine((Tests.Count - failed) + " passed, " + failed + " failed");
        return failed;
    }
}
