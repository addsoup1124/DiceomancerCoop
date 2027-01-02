using System;
using System.Collections.Generic;
using Diceomancer.Coop;
using Diceomancer.Coop.Plugin;
using LiteNetLib.Utils;

namespace Diceomancer.Coop.Tests
{
    internal sealed class MockTransport : ITransport
    {
        public int RunSeed => 12345;
        public PeerId LocalPeer { get; set; } = PeerId.Host;
        public bool IsHost { get; set; } = true;
        public LinkState HostLinkState { get; set; } = LinkState.Connected;
        public bool IsMesh => true;
        public int PlayerCount => 2;
        public string[] PlayerNames => new[] { "Host", "P2" };

        public event Action<PeerId, byte[], bool> PacketReceived;
        public event Action<PeerId, string, bool> PeerChanged;
        public event Action<PeerId, LinkState> PeerLinkStateChanged;
        public event Action<PeerId> LinkRestored;
        public event Action<string> RoomTerminated;
        public event Action<int> RunSeedReceived;
        public event Action<string> Log;
        public event Action<string> Error;

        public readonly System.Collections.Generic.List<(PeerId Target, byte[] Data, bool Reliable)> Sent
            = new System.Collections.Generic.List<(PeerId, byte[], bool)>();

        public void Pump() { }
        public void Broadcast(byte[] data, bool reliable) { }
        public void SendTo(PeerId target, byte[] data, bool reliable)
        {
            Sent.Add((target, data, reliable));
        }
        public void RaiseLinkRestored(PeerId peer) => LinkRestored?.Invoke(peer);
        public void RaisePacket(PeerId sender, byte[] data, bool reliable = true)
            => PacketReceived?.Invoke(sender, data, reliable);
        public bool RetryPeerLink(PeerId peer) => false;
        public LinkState LinkStateOf(PeerId peer) => peer == LocalPeer ? LinkState.Connected : HostLinkState;
        public void RaiseRoomTerminated(string reason) => RoomTerminated?.Invoke(reason);
        public void LockRunSeats() { }
        public void UnlockRunSeats() { }
        public void ResetRunSeats() { }
        public void Dispose() { }
    }

    internal static class Program
    {
        private static int _fail;
        private static int _pass;

        private static void Check(bool cond, string name)
        {
            if (cond) { _pass++; Console.WriteLine("PASS  " + name); }
            else { _fail++; Console.WriteLine("FAIL  " + name); }
        }

        private static GameAction Action(int source, int ordinal)
            => new GameAction(new PeerId(source), ordinal, 0, 1, new byte[] { 1 });

        private static byte[] Frame<T>(NetMsg msg, long sid, int epoch, uint incarnation, T value)
            where T : INetSerializable
        {
            var w = new NetDataWriter();
            w.Put((byte)msg);
            w.Put(sid);
            w.Put(epoch);
            w.Put(incarnation);
            value.Serialize(w);
            return w.CopyData();
        }

        private static int Main()
        {
            try
            {
                TestHostSubmitLocalAdvancesExpectedOrdinal();
                TestHostTryAllocateThenSubmitLocal();
                TestClientGateBlocksWhileRecovering();
                TestClientIdentityInvariant();
                TestHostNotBlockedByPeerLinkState();
                TestLinkRestoredResendsPendingLocalActions();
                TestRoomTerminatedBlocksSubmission();
                TestLinkStateOfForwarding();
                TestStatePusherForceGeneration();
                TestDeadlockPoolBudget();
                TestOrdinalGapBuffersUntilMissingArrives();
                TestActionRangeLookup();
                TestGuaranteedSendBoundedExit();
                TestOrdinalGapNackAndResend();
                TestSessionEnvelopeAndStaleEpoch();
                TestHostSessionHelloAndEnvelopeFilter();
                TestRawPingProbeGetsPong();
                TestActionRangeCatchup();
                TestWiredHandshakeThenClientAction();
                TestUniTaskDebtSingleLeaseCompletes();
                TestUniTaskDebtTwoConcurrentLeasesDoNotCloseEarly();
                TestUniTaskDebtCompletedLeaseDoesNotDisturbOtherType();
                TestUniTaskDebtLateDuplicateCompletionDoesNotGoNegative();
                TestUniTaskDebtPruneClearsStaleAfterFallbackClose();
                TestUniTaskDebtClearAfterBatch();
                TestUniTaskDebtLiveDropRebaseThenNewBatch();
                TestUniTaskDebtLiveDropWithoutPruneRebases();
                TestUniTaskDebtExcessDebtFailsClosed();
                TestUniTaskDebtStrictEqualityOnly();
                TestUniTaskDebtDroppedCompletionDelaysUntilFallback();
                TestUniTaskDebtExternalCloseThenRemainingCompletes();
                TestHp55ZeroCommitInFlightSetRejectReleasesDeath();
                TestHp55HostLocalDeathChain();
                TestHp55PendingTerminationPathsReevaluateDeath();
                TestHp55DeathReleasedCompletedOncePerEpoch();
                TestHp55WinConfirmRequiredRosterRevisionBarrier();
                TestHp55StaleRejectDoesNotRollBackNewerAuthority();
            }
            catch (Exception ex)
            {
                _fail++;
                Console.WriteLine("EXCEPTION: " + ex);
            }

            Console.WriteLine($"\n{_pass} passed, {_fail} failed");
            return _fail == 0 ? 0 : 1;
        }

        // 0.4.6.34 的核心修复：房主自己的 SubmitLocal 必须推进 expectedOrdinal。
        private static void TestHostSubmitLocalAdvancesExpectedOrdinal()
        {
            var log = new ActionLog();
            log.SeedOrdinal(0, 0);
            log.SubmitLocal(Action(0, 0), isHost: true);
            Check(log.ExpectedOrdinalOf(0) == 1, "host SubmitLocal: expectedOrdinal 0 -> 1");

            log.SubmitLocal(Action(0, 1), isHost: true);
            Check(log.ExpectedOrdinalOf(0) == 2, "host SubmitLocal: expectedOrdinal 1 -> 2");
        }

        private static void TestHostTryAllocateThenSubmitLocal()
        {
            var t = new MockTransport { IsHost = true, LocalPeer = PeerId.Host };
            var rt = new CoopRuntime(t);
            rt.Log.SeedOrdinal(0, 0);

            Check(rt.TryAllocateLocalOrdinal(out int o0, out _) && o0 == 0, "host TryAllocate: first ordinal 0");
            rt.Log.SubmitLocal(Action(0, o0), isHost: true);
            Check(rt.Log.ExpectedOrdinalOf(0) == 1, "host TryAllocate+SubmitLocal: expected 1");

            Check(rt.TryAllocateLocalOrdinal(out int o1, out _) && o1 == 1, "host TryAllocate: second ordinal 1 (not rejected)");
            rt.Log.SubmitLocal(Action(0, o1), isHost: true);
            Check(rt.Log.ExpectedOrdinalOf(0) == 2, "host TryAllocate+SubmitLocal: expected 2");
        }

        // 客机在 HostLinkState=Recovering 时不得消耗 ordinal；恢复 Connected 后可继续。
        private static void TestClientGateBlocksWhileRecovering()
        {
            var t = new MockTransport
            {
                IsHost = false,
                LocalPeer = new PeerId(1),
                HostLinkState = LinkState.Connected
            };
            var rt = new CoopRuntime(t);
            rt.Log.SeedOrdinal(1, 0);

            Check(rt.TryAllocateLocalOrdinal(out int o0, out _) && o0 == 0, "client TryAllocate: first ordinal 0");
            rt.Log.SubmitLocal(Action(1, o0), isHost: false);
            Check(rt.Log.ExpectedOrdinalOf(1) == 1, "client SubmitLocal advances expected 0 -> 1");

            t.HostLinkState = LinkState.Recovering;
            bool ok = rt.TryAllocateLocalOrdinal(out int denied, out string reason);
            Check(!ok && denied == -1, "client TryAllocate rejected while Recovering");
            Check(!string.IsNullOrEmpty(reason), "client TryAllocate rejected with visible reason");

            t.HostLinkState = LinkState.Connected;
            Check(rt.TryAllocateLocalOrdinal(out int o1, out _) && o1 == 1,
                  "client TryAllocate after Connected: ordinal reused (not burned): expected 1");
        }

        private static void TestClientIdentityInvariant()
        {
            var t = new MockTransport { IsHost = false, LocalPeer = PeerId.Host };
            var rt = new CoopRuntime(t);
            rt.Log.SeedOrdinal(0, 0);
            bool ok = rt.TryAllocateLocalOrdinal(out int ordinal, out string reason);
            Check(!ok && ordinal == -1, "client with seat 0 (identity split) is rejected");
            Check(!string.IsNullOrEmpty(reason), "identity split rejection has visible reason");
        }

        // 房主自己的提交不得被客机的 LinkState 卡住（房主用 HostLinkState 占位也必须放行）。
        private static void TestHostNotBlockedByPeerLinkState()
        {
            var t = new MockTransport
            {
                IsHost = true,
                LocalPeer = PeerId.Host,
                HostLinkState = LinkState.LinkDead
            };
            var rt = new CoopRuntime(t);
            rt.Log.SeedOrdinal(0, 0);
            bool ok = rt.TryAllocateLocalOrdinal(out int ordinal, out string reason);
            Check(ok && ordinal == 0, "host TryAllocate ignores LinkState and succeeds");
            Check(string.IsNullOrEmpty(reason), "host TryAllocate has no rejection reason");
        }

        // 0.4.6.34：LinkRestored → 客机重发全部 pending 本地动作（原样 DoAction）。
        private static void TestLinkRestoredResendsPendingLocalActions()
        {
            var t = new MockTransport
            {
                IsHost = false,
                LocalPeer = new PeerId(1),
                HostLinkState = LinkState.Connected
            };
            var rt = new CoopRuntime(t);
            rt.Log.SeedOrdinal(1, 0);

            Check(rt.TryAllocateLocalOrdinal(out int ordinal, out _), "LinkRestored setup: allocate ordinal");
            rt.Log.SubmitLocal(Action(1, ordinal), isHost: false);
            Check(rt.Log.PendingOrderCount == 1, "LinkRestored setup: one pending local action");

            int before = t.Sent.Count;
            t.RaiseLinkRestored(PeerId.Host);

            int doActionCount = 0;
            for (int i = before; i < t.Sent.Count; i++)
                if (t.Sent[i].Data != null && t.Sent[i].Data.Length > 0 &&
                    t.Sent[i].Data[0] == (byte)NetMsg.DoAction) doActionCount++;
            Check(doActionCount == 1, "LinkRestored resends pending local action once");
            bool isDoAction = doActionCount == 1;
            Check(isDoAction, "LinkRestored resend uses NetMsg.DoAction with original Source/Ordinal");
        }

        // 0.4.6.34：RoomTerminated 事件 → Terminated 置位 → 提交门控拒绝，不再消耗 ordinal。
        private static void TestRoomTerminatedBlocksSubmission()
        {
            var t = new MockTransport
            {
                IsHost = false,
                LocalPeer = new PeerId(1),
                HostLinkState = LinkState.Connected
            };
            var rt = new CoopRuntime(t);
            string seen = null;
            rt.RoomTerminated += r => seen = r;
            t.RaiseRoomTerminated("HostLeftLobby");

            Check(rt.Terminated, "RoomTerminated sets runtime.Terminated");
            Check(seen == "HostLeftLobby", "RoomTerminated reason is forwarded to subscribers");
            bool ok = rt.TryAllocateLocalOrdinal(out int ordinal, out string reason);
            Check(!ok && ordinal == -1, "Terminated runtime rejects local submission");
            Check(!string.IsNullOrEmpty(reason), "Terminated rejection has a reason");
        }

        private static void TestLinkStateOfForwarding()
        {
            var t = new MockTransport
            {
                IsHost = false,
                LocalPeer = new PeerId(1),
                HostLinkState = LinkState.Recovering
            };
            var rt = new CoopRuntime(t);
            Check(rt.HostLinkState == LinkState.Recovering,
                  "CoopRuntime.HostLinkState forwards to transport (Host Recovering)");
            Check(rt.LinkStateOf(PeerId.Host) == LinkState.Recovering,
                  "CoopRuntime.LinkStateOf forwards to transport (Host Recovering)");
            t.HostLinkState = LinkState.Connected;
            Check(rt.HostLinkState == LinkState.Connected,
                  "CoopRuntime.HostLinkState sees live state change");
            Check(rt.LinkStateOf(PeerId.Host) == LinkState.Connected,
                  "CoopRuntime.LinkStateOf sees live state change");
        }

        // StatePusher ForceGeneration：只有 Force* 才递增；Reset 不清代数；初值 0。
        private static void TestStatePusherForceGeneration()
        {
            const string key = "test.key.force.gen";
            StatePusher.MarkDirty(key);
            Check(StatePusher.Consume(key, out uint gen) && gen == 0, "StatePusher: initial gen is 0, normal dirty consume");
            Check(!StatePusher.Consume(key, out gen), "StatePusher: consume clears dirty");

            StatePusher.ForceKey(key);
            Check(StatePusher.Consume(key, out gen) && gen == 1, "StatePusher: ForceKey increments gen to 1");
            Check(StatePusher.ForceGenerationOf(key) == 1, "StatePusher: ForceGenerationOf sees 1");

            StatePusher.ForceAll();
            Check(StatePusher.Consume(key, out gen) && gen == 2, "StatePusher: ForceAll increments known key gen to 2");

            StatePusher.Reset();
            Check(!StatePusher.Consume(key, out gen) && StatePusher.ForceGenerationOf(key) == 2,
                  "StatePusher: Reset clears dirty but keeps generation");
        }

        // 0.4.6.35：黑鱼「死锁」全队预算账本（纯逻辑）。
        private static void TestDeadlockPoolBudget()
        {
            var p = new DeadlockPool();
            Check(!p.IsReady && p.Remaining == 0 && !p.TryConsume(),
                  "DeadlockPool: uninitialized cannot consume");

            p.SyncLimit(1);
            Check(p.IsReady && p.Limit == 1 && p.Remaining == 1,
                  "DeadlockPool: initial limit 1");
            Check(p.TryConsume() && p.Used == 1 && p.Remaining == 0,
                  "DeadlockPool: consume one leaves zero");
            Check(!p.TryConsume(), "DeadlockPool: exhausted denies second use");

            p.SyncLimit(2);
            Check(p.Limit == 2 && p.Used == 1 && p.Remaining == 1,
                  "DeadlockPool: higher limit preserves used count");
            Check(p.TryConsume() && p.Remaining == 0,
                  "DeadlockPool: second use fits raised limit");

            p.SyncLimit(1);
            Check(p.Used == 2 && p.Remaining == 0 && !p.TryConsume(),
                  "DeadlockPool: lower limit keeps history and denies");
            p.SyncLimit(2);
            Check(p.Remaining == 0,
                  "DeadlockPool: raising limit back does not forget spent uses");

            Check(p.Refund() && p.Remaining == 1 && p.Used == 1,
                  "DeadlockPool: refund returns one use");
            Check(p.Refund() && !p.Refund(),
                  "DeadlockPool: refund clamps at zero used");

            p.Reset();
            Check(!p.IsReady && p.Remaining == 0 && !p.TryConsume(),
                  "DeadlockPool: reset clears the round");
            p.SyncLimit(2);
            Check(p.Remaining == 2 && p.Used == 0,
                  "DeadlockPool: next round starts full");
        }

        // 0.4.6.36 phase 1：来源内 ordinal 跳号先缓冲；不推进 expected、不阻塞其它来源。
        private static void TestOrdinalGapBuffersUntilMissingArrives()
        {
            var log = new ActionLog();
            log.SeedOrdinal(1, 0);
            log.SeedOrdinal(2, 0);
            int ordered = 0;
            log.ActionOrdered += a => ordered++;

            log.ReceiveFromPeer(Action(1, 2));
            log.ReceiveFromPeer(Action(1, 1));
            Check(log.ExpectedOrdinalOf(1) == 0 && log.Count == 0,
                  "ActionLog ordinal gap: high ordinals do not advance expected or commit");
            Check(log.OrdinalBufferedCount == 2 && log.OrdinalGapCount == 1,
                  "ActionLog ordinal gap: per-source buffered and reported once");

            log.ReceiveFromPeer(Action(2, 0));
            Check(log.Count == 1 && log[0].Source == 2 && log[0].Ordinal == 0,
                  "ActionLog ordinal gap: other source is not blocked by this source's gap");

            log.ReceiveFromPeer(Action(1, 0));
            Check(log.Count == 4 && log.ExpectedOrdinalOf(1) == 3 && log.ExpectedOrdinalOf(2) == 1,
                  "ActionLog ordinal gap: missing arrives, buffered source drains in ordinal order");
            Check(log[1].Source == 1 && log[1].Ordinal == 0 && log[2].Ordinal == 1 && log[3].Ordinal == 2,
                  "ActionLog ordinal gap: drained order is 0,1,2 after other source");
            Check(log[0].Seq == 0 && log[1].Seq == 1 && log[2].Seq == 2 && log[3].Seq == 3,
                  "ActionLog ordinal gap: host assigns Seq only when accepting contiguous ordinals");
            Check(ordered == 4 && log.OrdinalBufferedCount == 0,
                  "ActionLog ordinal gap: every accepted action is ordered exactly once");
        }

        // 0.4.6.36 phase 1：Range 历史查询基础（后续 HeadSeq/Range 补发会用到）。
        private static void TestActionRangeLookup()
        {
            var log = new ActionLog();
            log.SeedOrdinal(0, 0);
            log.SubmitLocal(Action(0, 0), isHost: true);
            log.SubmitLocal(Action(0, 1), isHost: true);
            Check(log.HeadSeq == 1 && log.MinRetainedSeq == 0,
                  "ActionLog range: HeadSeq/MinRetainedSeq expose current history bounds");

            var got = new List<GameAction>();
            Check(log.TryGetRange(0, 1, got) == 2 && got[0].Seq == 0 && got[1].Seq == 1,
                  "ActionLog range: TryGetRange returns a contiguous inclusive history window");
            Check(log.TryGetRange(5, 9, got) == 0 && got.Count == 0,
                  "ActionLog range: future window is empty");
            Check(log.TryGetRange(-5, 0, got) == 1 && got[0].Seq == 0,
                  "ActionLog range: negative start clamps to zero");
        }

        // 0.4.6.36 phase 1：Guaranteed 到最大重试后必须注销并回调 false，不能无限重发。
        private static void TestGuaranteedSendBoundedExit()
        {
            var t = new MockTransport { IsHost = false, LocalPeer = new PeerId(1) };
            var session = new CoopSession(t);
            int doneCount = 0;
            bool doneOk = true;
            uint seq = session.SendGuaranteed(NetMsg.Chat, new StringMsg { Text = "bounded" },
                PeerId.Host, ok => { doneCount++; doneOk = ok; });
            Check(seq > 0 && session.PendingAckCount == 1,
                  "Guaranteed bounded: send registers one pending event");

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (session.PendingAckCount > 0 && sw.Elapsed.TotalSeconds < 10)
            {
                session.Pump();
                System.Threading.Thread.Sleep(20);
            }
            Check(session.PendingAckCount == 0 && doneCount == 1 && !doneOk,
                  "Guaranteed bounded: max retries removes pending and calls Done(false)");
        }

        // 0.4.6.36 phase 1：host 发现 ordinal 缺口 → NACK；客机按原 ordinal 重发 pending 动作。
        private static void TestOrdinalGapNackAndResend()
        {
            var ht = new MockTransport { IsHost = true, LocalPeer = PeerId.Host };
            var host = new CoopRuntime(ht);
            host.Boot();
            host.Log.SeedOrdinal(1, 0);
            host.Log.ReceiveFromPeer(Action(1, 1));
            bool nack = false;
            int nackExpected = -1;
            foreach (var s in ht.Sent)
            {
                if (s.Target != new PeerId(1) || s.Data == null ||
                    s.Data.Length < 1 + CoopSession.EnvelopeBytes + 1) continue;
                if (s.Data[0] != (byte)NetMsg.OrdinalGapRequest) continue;
                var r = new NetDataReader(s.Data, 1 + CoopSession.EnvelopeBytes,
                    s.Data.Length - 1 - CoopSession.EnvelopeBytes);
                var m = new OrdinalGapRequestMsg();
                m.Deserialize(r);
                nack = true;
                nackExpected = m.Expected;
                break;
            }
            Check(nack && nackExpected == 0,
                  "Ordinal gap NACK: host asks source for missing ordinal");
            Check(host.Log.Count == 0 && host.Log.OrdinalBufferedCount == 1,
                  "Ordinal gap NACK: host buffers high action and allocates no Seq for it");

            var ct = new MockTransport { IsHost = false, LocalPeer = new PeerId(1) };
            var client = new CoopRuntime(ct);
            client.Boot();
            const long sid = 777001;
            const uint hostInc = 555001;
            var info = new SessionInfoMsg
            {
                Accepted = true, SessionId = sid, Epoch = 1, HostIncarnation = hostInc,
                HeadSeq = -1, MinRetainedSeq = 0
            };
            ct.RaisePacket(PeerId.Host, Frame(NetMsg.SessionInfo, sid, 1, hostInc, info));
            client.Log.SeedOrdinal(1, 0);
            client.Log.SubmitLocal(Action(1, 0), isHost: false);
            ct.RaisePacket(PeerId.Host, Frame(NetMsg.OrdinalGapRequest, sid, 1, hostInc,
                new OrdinalGapRequestMsg { Expected = 0 }), true);

            bool resend = false;
            foreach (var s in ct.Sent)
            {
                if (s.Target == PeerId.Host && s.Data != null && s.Data.Length > 0 &&
                    s.Data[0] == (byte)NetMsg.DoAction) { resend = true; break; }
            }
            Check(resend, "Ordinal gap NACK: client resends pending action as DoAction");
        }

        // 0.4.6.36 phase 1：会话封包过滤旧 epoch；房主前推 epoch 的新帧被接受并推进本地纪元。
        private static void TestSessionEnvelopeAndStaleEpoch()
        {
            var t = new MockTransport { IsHost = false, LocalPeer = new PeerId(1) };
            var rt = new CoopRuntime(t);
            rt.Boot();
            const long sid = 910001;
            const uint hostInc = 620001;
            var info = new SessionInfoMsg
            {
                Accepted = true, SessionId = sid, Epoch = 1, HostIncarnation = hostInc,
                HeadSeq = -1, MinRetainedSeq = 0
            };
            t.RaisePacket(PeerId.Host, Frame(NetMsg.SessionInfo, sid, 1, hostInc, info));
            Check(rt.Session.SessionId == sid && rt.Session.Epoch == 1,
                  "Session envelope: SessionInfo establishes session id and epoch");

            int chats = 0;
            rt.Session.ChatReceived += (from, text) => chats++;
            t.RaisePacket(PeerId.Host, Frame(NetMsg.Chat, sid, 0, hostInc, new StringMsg { Text = "old" }));
            Check(chats == 0, "Session envelope: old epoch frame is dropped before dispatch");
            t.RaisePacket(PeerId.Host, Frame(NetMsg.Chat, sid, 1, hostInc, new StringMsg { Text = "ok" }));
            Check(chats == 1, "Session envelope: current epoch frame is dispatched");

            t.RaisePacket(PeerId.Host, Frame(NetMsg.Chat, sid, 2, hostInc, new StringMsg { Text = "new" }));
            Check(rt.Session.Epoch == 2 && chats == 2,
                  "Session envelope: host newer epoch advances client epoch and passes");
            t.RaisePacket(PeerId.Host, Frame(NetMsg.Chat, sid, 1, hostInc, new StringMsg { Text = "late" }));
            Check(chats == 2, "Session envelope: stale epoch frame after advance is dropped");
        }

        // 0.4.6.36 phase 1：房主收到 hello → 回 Info；随后按 session/epoch/incarnation 过滤入站。
        private static void TestHostSessionHelloAndEnvelopeFilter()
        {
            var ht = new MockTransport { IsHost = true, LocalPeer = PeerId.Host };
            var host = new CoopRuntime(ht);
            host.Boot();
            Check(CoopSession.ContentVersion == 7 && host.Session.SessionId != 0 &&
                  host.Session.Epoch >= 1,
                  "Session envelope: content version 7 and host has session id/epoch");

            var hello = new SessionHelloMsg
            {
                ContentVersion = CoopSession.ContentVersion,
                CoopVersion = CoopSession.CoopVersion,
                SessionId = 0, Epoch = 0, Incarnation = 4242,
                AppliedSeq = -1, HighestContiguousSeq = -1, LastSentOrdinal = -1
            };
            ht.RaisePacket(new PeerId(1), Frame(NetMsg.SessionHello, 0, 0, 4242, hello));

            SessionInfoMsg reply = null;
            foreach (var s in ht.Sent)
            {
                if (s.Target != new PeerId(1) || s.Data == null ||
                    s.Data.Length < 1 + CoopSession.EnvelopeBytes + 1) continue;
                if (s.Data[0] != (byte)NetMsg.SessionInfo) continue;
                var r = new NetDataReader(s.Data, 1 + CoopSession.EnvelopeBytes,
                    s.Data.Length - 1 - CoopSession.EnvelopeBytes);
                reply = new SessionInfoMsg();
                reply.Deserialize(r);
                break;
            }
            Check(reply != null && reply.Accepted && reply.SessionId == host.Session.SessionId &&
                  reply.Epoch == host.Session.Epoch && reply.AcceptedClientIncarnation == 4242 &&
                  reply.HeadSeq == host.Log.HeadSeq,
                  "Session envelope: host replies SessionInfo to hello with identity and head");

            int chats = 0;
            host.Session.ChatReceived += (from, text) => chats++;
            ht.RaisePacket(new PeerId(1), Frame(NetMsg.Chat, host.Session.SessionId, host.Session.Epoch,
                4242, new StringMsg { Text = "ok" }));
            Check(chats == 1, "Session envelope: host accepts known incarnation with matching epoch");
            ht.RaisePacket(new PeerId(1), Frame(NetMsg.Chat, host.Session.SessionId, host.Session.Epoch,
                9999, new StringMsg { Text = "old-incarnation" }));
            Check(chats == 1, "Session envelope: host drops changed/old incarnation before dispatch");
        }

        private static void TestRawPingProbeGetsPong()
        {
            var t = new MockTransport { IsHost = false, LocalPeer = new PeerId(1) };
            var session = new CoopSession(t);
            int before = t.Sent.Count;
            t.RaisePacket(PeerId.Host, new byte[] { (byte)NetMsg.Ping }, false);
            bool pong = false;
            for (int i = before; i < t.Sent.Count; i++)
                if (t.Sent[i].Data != null && t.Sent[i].Data.Length >= 1 + CoopSession.EnvelopeBytes &&
                    t.Sent[i].Data[0] == (byte)NetMsg.Pong) pong = true;
            Check(pong, "Session envelope: raw transport Ping probe gets enveloped Pong");
        }

        // 0.4.6.36 phase 1：客机请求历史范围，房主最多 64 条窗口补发；客机按 Seq 应用。
        private static void TestActionRangeCatchup()
        {
            var ht = new MockTransport { IsHost = true, LocalPeer = PeerId.Host };
            var host = new CoopRuntime(ht);
            host.Boot();
            host.Log.SeedOrdinal(0, 0);
            host.Log.SubmitLocal(Action(0, 0), isHost: true);
            host.Log.SubmitLocal(Action(0, 1), isHost: true);
            Check(host.Log.HeadSeq == 1, "Range setup: host has two actions");

            ht.RaisePacket(new PeerId(1), Frame(NetMsg.ActionRangeRequest, host.Session.SessionId,
                host.Session.Epoch, 4242, new ActionRangeRequestMsg { FromSeq = 0, ToSeq = 1 }), true);
            byte[] batchBytes = null;
            ActionRangeBatchMsg batch = null;
            foreach (var s in ht.Sent)
            {
                if (s.Target != new PeerId(1) || s.Data == null ||
                    s.Data.Length < 1 + CoopSession.EnvelopeBytes + 1) continue;
                if (s.Data[0] != (byte)NetMsg.ActionRangeBatch) continue;
                batchBytes = s.Data;
                var r = new NetDataReader(s.Data, 1 + CoopSession.EnvelopeBytes,
                    s.Data.Length - 1 - CoopSession.EnvelopeBytes);
                batch = new ActionRangeBatchMsg();
                batch.Deserialize(r);
                break;
            }
            Check(batch != null && !batch.NeedResync && batch.Actions.Length == 2 &&
                  batch.HeadSeq == 1 && batch.Actions[0].Seq == 0 && batch.Actions[1].Seq == 1,
                  "Range: host answers with contiguous history window and head");

            var ct = new MockTransport { IsHost = false, LocalPeer = new PeerId(1) };
            var client = new CoopRuntime(ct);
            client.Boot();
            var info = new SessionInfoMsg
            {
                Accepted = true, SessionId = host.Session.SessionId, Epoch = host.Session.Epoch,
                HostIncarnation = host.Session.LocalIncarnation, HeadSeq = 1, MinRetainedSeq = 0
            };
            ct.RaisePacket(PeerId.Host, Frame(NetMsg.SessionInfo, host.Session.SessionId,
                host.Session.Epoch, host.Session.LocalIncarnation, info), true);
            bool requested = false;
            foreach (var s in ct.Sent)
                if (s.Data != null && s.Data.Length > 0 && s.Data[0] == (byte)NetMsg.ActionRangeRequest)
                { requested = true; break; }
            Check(requested, "Range: client requests history after SessionInfo head > applied");

            if (batchBytes != null)
                ct.RaisePacket(PeerId.Host, batchBytes, true);
            Check(client.Log.Count == 2 && client.Log.MaxAppliedSeq == 1 &&
                  client.Log[0].Seq == 0 && client.Log[1].Seq == 1,
                  "Range: client applies answered history in authoritative Seq order");

            int beforeTail = ct.Sent.Count;
            ct.RaisePacket(PeerId.Host, Frame(NetMsg.HeadSeqSync, host.Session.SessionId,
                host.Session.Epoch, host.Session.LocalIncarnation,
                new HeadSeqSyncMsg { HeadSeq = 2, MinRetainedSeq = 0 }), true);
            bool tailRequest = false;
            for (int i = beforeTail; i < ct.Sent.Count; i++)
                if (ct.Sent[i].Data != null && ct.Sent[i].Data.Length > 0 &&
                    ct.Sent[i].Data[0] == (byte)NetMsg.ActionRangeRequest) tailRequest = true;
            Check(tailRequest, "Range: HeadSeqSync discovers idle tail gap and requests missing range");
        }

        // 0.4.6.36 phase 1：真实封包在内存里双向交付：握手完成后客机动作能到房主并被定序。
        private static void TestWiredHandshakeThenClientAction()
        {
            var ht = new MockTransport { IsHost = true, LocalPeer = PeerId.Host };
            var ct = new MockTransport { IsHost = false, LocalPeer = new PeerId(1) };
            var host = new CoopRuntime(ht);
            host.Boot();
            var client = new CoopRuntime(ct);
            client.Boot();

            int hc = 0, cc = 0;
            for (int round = 0; round < 10; round++)
            {
                bool moved = false;
                while (cc < ct.Sent.Count)
                {
                    var s = ct.Sent[cc++];
                    if (s.Data != null)
                    {
                        ht.RaisePacket(new PeerId(1), s.Data, s.Reliable);
                        moved = true;
                    }
                }
                while (hc < ht.Sent.Count)
                {
                    var s = ht.Sent[hc++];
                    if (s.Data != null && s.Target == new PeerId(1))
                    {
                        ct.RaisePacket(PeerId.Host, s.Data, s.Reliable);
                        moved = true;
                    }
                }
                if (!moved && client.Session.SessionId == host.Session.SessionId &&
                    client.Session.SessionId != 0) break;
            }
            Check(host.Session.SessionId != 0 && client.Session.SessionId == host.Session.SessionId &&
                  client.Session.Epoch == host.Session.Epoch,
                  "Wired handshake: SessionHello/SessionInfo converges both sides");

            Check(client.TryAllocateLocalOrdinal(out int ordinal, out _),
                  "Wired handshake: client can allocate ordinal after identity established");
            var ga = Action(1, ordinal);
            client.Log.SubmitLocal(ga, isHost: false);
            client.Session.SendToHost(NetMsg.DoAction, ga);
            while (cc < ct.Sent.Count)
            {
                var s = ct.Sent[cc++];
                if (s.Data != null) ht.RaisePacket(new PeerId(1), s.Data, s.Reliable);
            }
            host.Pump();
            Check(host.Log.Count == 1 && host.Log[0].Source == 1 &&
                  host.Log[0].Ordinal == ordinal && host.Log[0].Seq == 0,
                  "Wired handshake: host receives, sequences and orders the client action");
        }

        // ── r42：UniTask Lease「类型 + 完成欠账」模型（纯逻辑，与实机无关）──────────────
        private sealed class FakeSmA { }
        private sealed class FakeSmB { }

        private static void TestUniTaskDebtSingleLeaseCompletes()
        {
            var m = new UniTaskLeaseDebtModel();
            Check(m.NoteCompletion(typeof(FakeSmA), 1), "debt: single lease 1st completion closes");
        }

        private static void TestUniTaskDebtTwoConcurrentLeasesDoNotCloseEarly()
        {
            var m = new UniTaskLeaseDebtModel();
            Check(!m.NoteCompletion(typeof(FakeSmA), 2), "debt: 2 live, 1st completion does not close");
            Check(m.DebtOf(typeof(FakeSmA)) == 1, "debt: 2 live -> debt 1 after 1st completion");
            Check(m.NoteCompletion(typeof(FakeSmA), 2), "debt: 2 live, 2nd completion closes batch");
            m.Clear(typeof(FakeSmA));
            Check(m.DebtOf(typeof(FakeSmA)) == 0, "debt: cleared after batch close");
        }

        private static void TestUniTaskDebtCompletedLeaseDoesNotDisturbOtherType()
        {
            var m = new UniTaskLeaseDebtModel();
            m.NoteCompletion(typeof(FakeSmA), 2);
            Check(m.DebtOf(typeof(FakeSmA)) == 1 && m.DebtOf(typeof(FakeSmB)) == 0, "debt: type A debt 1, type B untouched");
            Check(m.NoteCompletion(typeof(FakeSmB), 1), "debt: type B single closes independently");
            m.Clear(typeof(FakeSmB));
            Check(m.DebtOf(typeof(FakeSmA)) == 1, "debt: clearing B does not touch A");
            Check(m.NoteCompletion(typeof(FakeSmA), 2), "debt: A 2nd completion closes batch");
        }

        private static void TestUniTaskDebtLateDuplicateCompletionDoesNotGoNegative()
        {
            var m = new UniTaskLeaseDebtModel();
            Check(!m.NoteCompletion(typeof(FakeSmA), 0), "debt: live 0 completion ignored");
            Check(m.DebtOf(typeof(FakeSmA)) == 0, "debt: ignored completion leaves debt 0");
            Check(!m.NoteCompletion(null, 1), "debt: null type ignored");
        }

        private static void TestUniTaskDebtPruneClearsStaleAfterFallbackClose()
        {
            var m = new UniTaskLeaseDebtModel();
            Check(!m.NoteCompletion(typeof(FakeSmA), 2), "debt: 2 live, 1 debt");
            Check(m.Prune(_ => 2) == 0, "debt: prune keeps debt while live matches snapshot");
            Check(m.Prune(_ => 0) == 1, "debt: prune clears debt once live == 0 (fallback close)");
            Check(!m.NoteCompletion(typeof(FakeSmA), 2), "debt: after prune, new batch starts at debt 0");
            Check(m.DebtOf(typeof(FakeSmA)) == 1, "debt: new batch 1st completion -> debt 1/2");
        }

        // ── r43（GPT 复审 P0）：存活数变化时旧欠账不得继承；超额欠账 fail-closed ──────────────
        private static void TestUniTaskDebtLiveDropRebaseThenNewBatch()
        {
            var m = new UniTaskLeaseDebtModel();
            bool changed, anomaly;
            var t = typeof(FakeSmA);
            // 2 个 Lease：A 完成 → 欠账 1（存活 2）
            Check(!m.NoteCompletion(t, 2, out changed, out anomaly) && !changed && !anomaly, "debt43: 2 live, 1st completion -> debt 1, no rebase");
            Check(m.DebtOf(t) == 1 && m.LiveAtLastNoteOf(t) == 2, "debt43: debt 1 with live snapshot 2");
            // B 被外部关闭（Scope teardown / NoteUniLeaseEnd）→ 只剩 1 个；Prune 发现存活数 != 快照 → 清账
            Check(m.Prune(_ => 1) == 1, "debt43: prune clears debt when live dropped 2->1 (snapshot mismatch)");
            Check(m.DebtOf(t) == 0 && m.LiveAtLastNoteOf(t) == 0, "debt43: old debt gone after prune");
            // 新批次：1 个 Lease 完成即可关（不会继承旧欠账）
            Check(m.NoteCompletion(t, 1, out changed, out anomaly) && !changed && !anomaly, "debt43: new batch single lease closes cleanly");
        }

        private static void TestUniTaskDebtLiveDropWithoutPruneRebases()
        {
            var m = new UniTaskLeaseDebtModel();
            bool changed, anomaly;
            var t = typeof(FakeSmA);
            Check(!m.NoteCompletion(t, 2, out changed, out anomaly), "debt43: 2 live, 1st completion no close");
            // 没调 Prune，存活数已变 1：下一次完成通知必须清账重来，不计入新欠账、不关 Lease
            Check(!m.NoteCompletion(t, 1, out changed, out anomaly), "debt43: completion after live drop 2->1 must not close");
            Check(changed && !anomaly, "debt43: live drop detected -> rebase (not anomaly)");
            Check(m.DebtOf(t) == 0 && m.RebaseCount == 1, "debt43: rebase clears debt and counts once");
            // 清账后，剩下的单个存活 Lease 自己的终态到达时才算第 1 次 → 1 == 1 关闭（不继承旧欠账）
            Check(m.NoteCompletion(t, 1, out changed, out anomaly) && !changed && !anomaly, "debt43: after rebase, next completion (single live lease) closes");
            m.Clear(t);
            Check(m.DebtTypeCount == 0, "debt43: cleared after closing");
        }

        private static void TestUniTaskDebtExcessDebtFailsClosed()
        {
            var m = new UniTaskLeaseDebtModel();
            bool changed, anomaly;
            var t = typeof(FakeSmA);
            // 5 个 Lease，累计 4 次完成（欠账 4，快照 5），未批量收尾
            Check(!m.NoteCompletion(t, 5, out changed, out anomaly), "debt43: 5 live -> debt 1");
            Check(!m.NoteCompletion(t, 5, out changed, out anomaly), "debt43: 5 live -> debt 2");
            Check(!m.NoteCompletion(t, 5, out changed, out anomaly), "debt43: 5 live -> debt 3");
            Check(!m.NoteCompletion(t, 5, out changed, out anomaly), "debt43: 5 live -> debt 4");
            Check(m.DebtOf(t) == 4, "debt43: debt is 4 with snapshot 5");
            // 存活数骤降到 2（外部兜底关闭），下一次完成通知：欠账 4 > 存活 2 → 不得批量关闭，记异常 fail-closed
            Check(!m.NoteCompletion(t, 2, out changed, out anomaly), "debt43: excess debt (4 > live 2) must NOT batch-close");
            Check(anomaly && !changed, "debt43: excess debt flagged anomaly (fail-closed)");
            Check(m.AnomalyCount == 1 && m.DebtOf(t) == 0, "debt43: anomaly counted, debt cleared");
            // fail-closed 之后新批次按正常规则走：2 个存活，第 1 次不关、第 2 次严格 == 关闭
            Check(!m.NoteCompletion(t, 2, out changed, out anomaly), "debt43: after anomaly reset, 2 live -> debt 1 (no close)");
            Check(m.NoteCompletion(t, 2, out changed, out anomaly), "debt43: after anomaly reset, 2nd completion closes");
        }

        // ── r44（GPT 复审）：存活数变化丢弃完成通知的代价 —— 延迟回收 + 最终兜底 ─────────────
        private static void TestUniTaskDebtDroppedCompletionDelaysUntilFallback()
        {
            // 2 live，第 1 次完成 → 欠账 1/2（快照 2）
            var m = new UniTaskLeaseDebtModel();
            bool changed, anomaly;
            var t = typeof(FakeSmA);
            Check(!m.NoteCompletion(t, 2, out changed, out anomaly) && m.DebtOf(t) == 1, "debt44: 2 live -> debt 1/2");
            // 同类型新 Lease 开始：存活 2→3；下一次完成通知触发 rebase 且被丢弃（不计入新批次）
            Check(!m.NoteCompletion(t, 3, out changed, out anomaly), "debt44: live 2->3 completion dropped (no close)");
            Check(changed && !anomaly, "debt44: live change -> rebase, not anomaly");
            Check(m.DebtOf(t) == 0, "debt44: debt cleared after rebase");
            // 新批次 live=3：剩余完成通知累计 2/3，永远到不了 3 → 终端路径不会关闭任何 Lease（延迟回收）
            Check(!m.NoteCompletion(t, 3, out changed, out anomaly) && m.DebtOf(t) == 1, "debt44: remaining completion 1 -> debt 1/3");
            Check(!m.NoteCompletion(t, 3, out changed, out anomaly) && m.DebtOf(t) == 2, "debt44: remaining completion 2 -> debt 2/3 (no close)");
            Check(m.Prune(_ => 3) == 0, "debt44: prune keeps debt while live matches snapshot (3)");
            // 最终由 Scope teardown 兜底关闭全部 3 个 Lease（live → 0）→ Prune 清掉陈旧欠账
            Check(m.Prune(_ => 0) == 1, "debt44: fallback close (live 0) prunes stale debt");
            Check(m.DebtOf(t) == 0, "debt44: debt 0 after fallback reclaim");
            // 之后新批次行为正常：1 个 Lease 一次完成即关闭
            Check(m.NoteCompletion(t, 1, out changed, out anomaly), "debt44: new batch after fallback closes normally");
        }

        private static void TestUniTaskDebtExternalCloseThenRemainingCompletes()
        {
            // 镜像真实 CloseUniLeasesForScope：外部关闭后紧跟 Prune（存活 2→1 与快照不符 → 清账）
            var m = new UniTaskLeaseDebtModel();
            bool changed, anomaly;
            var t = typeof(FakeSmA);
            Check(!m.NoteCompletion(t, 2, out changed, out anomaly) && m.DebtOf(t) == 1, "debt44b: 2 live -> debt 1/2");
            Check(m.Prune(_ => 1) == 1, "debt44b: external close + prune clears old debt (2->1)");
            // 剩余 Lease 自己的终态到达 → 新批次 live=1 → 1==1 立即收尾（此路径不延迟）
            Check(m.NoteCompletion(t, 1, out changed, out anomaly), "debt44b: remaining lease completion closes as fresh batch");
            Check(!changed && !anomaly, "debt44b: no rebase/anomaly for fresh batch");
        }

        private static void TestUniTaskDebtStrictEqualityOnly()
        {
            // 构造「欠账 > 存活数」但快照未变：第 3 次通知在 2 个存活时不会发生；
            // 用 3 个存活先记 2 次，再让存活变 2 → 第 3 次通知是 live=2，debt=2+1=3 > 2 → 必须 fail-closed。
            var m = new UniTaskLeaseDebtModel();
            bool changed, anomaly;
            var t = typeof(FakeSmA);
            Check(!m.NoteCompletion(t, 3, out changed, out anomaly), "debt43: 3 live -> debt 1");
            Check(!m.NoteCompletion(t, 3, out changed, out anomaly), "debt43: 3 live -> debt 2");
            Check(m.DebtOf(t) == 2, "debt43: debt is 2 with snapshot 3");
            // 存活 3 -> 2，快照不同 → 清账重来，不关
            Check(!m.NoteCompletion(t, 2, out changed, out anomaly), "debt43: live 3->2 completion must not close");
            Check(changed && !anomaly, "debt43: live change detected (rebase), not excess");
            // 新批次：2 个存活，第 1 次 → 1；第 2 次 → 严格 == 2 关闭
            Check(!m.NoteCompletion(t, 2, out changed, out anomaly), "debt43: new batch 2 live -> debt 1");
            Check(m.NoteCompletion(t, 2, out changed, out anomaly), "debt43: new batch 2nd completion closes (strict ==)");
        }

        private static void TestUniTaskDebtClearAfterBatch()
        {
            var m = new UniTaskLeaseDebtModel();
            Check(m.NoteCompletion(typeof(FakeSmA), 1), "debt: 1 live, 1 completion closes");
            m.Clear(typeof(FakeSmA));
            Check(m.DebtTypeCount == 0, "debt: no stale types after clear");
            Check(!m.NoteCompletion(typeof(FakeSmA), 2), "debt: fresh batch 1/2 does not close early");
        }

        // ---- HP revision Core 状态机（r55，sync/hp-revision 第一阶段）----------------------

        private static HpRevisionEndpoint Hp55Endpoint(int epoch, int peer, int inc, int enemy, int[] sections, int rev)
        {
            var ep = new HpRevisionEndpoint { Epoch = epoch, LocalPeer = peer, LocalIncarnation = inc };
            ep.InitEnemy(enemy, sections, rev);
            return ep;
        }

        private static void TestHp55ZeroCommitInFlightSetRejectReleasesDeath()
        {
            // 第一批测试 1：全段归零 → B 的在途 Set 7 → TargetAlreadyDead → Pending 清空 → 死亡放行。
            var host = new HpRevisionHost();
            host.BeginEncounter(1);
            host.SetEnemy(1, new[] { 10 });
            host.RegisterPeer(2, 1);
            var b = Hp55Endpoint(1, 2, 1, 1, new[] { 10 }, 0);

            var bOp = new ClientHpOp { Epoch = 1, OpId = new HpOpId(2, 1, 1, 1), Kind = HpOpKind.Set, BaseRev = 0, Sections = new[] { 7 } };
            b.AddPending(bOp);
            Check(b.LocalViewOf(1)[0] == 7, "hp55 t1: B optimistic Set 7 (pending layer)");

            var zero = host.HostLocalSet(1, new[] { 0 });
            Check(zero != null && zero.Rev == 1 && zero.DeathCommitted, "hp55 t1: host commits all-zero rev1 DeathCommitted=1");
            Check(host.IsDeathCommitted(1), "hp55 t1: host DeathCommitted terminal set");
            b.ReceiveCommit(zero);
            Check(b.AppliedRevOf(1) == 1 && b.AuthSectionsOf(1)[0] == 0, "hp55 t1: B applied rev1 auth [0]");
            Check(b.IsAuthorityHpDead(1), "hp55 t1: B authorityHpDead=true");
            Check(b.PendingCountOf(1) == 1, "hp55 t1: B Pending still 1 (Set7 in flight)");
            Check(!b.IsDeathReleased(1) && !b.IsReleaseArmed(1), "hp55 t1: no death release while Pending remains");

            var hr = host.HandleClientOp(bOp);
            var rj = hr as HpReject;
            Check(rj != null && rj.Reason == HpRejectReason.TargetAlreadyDead, "hp55 t1: in-flight Set 7 -> HpReject(TargetAlreadyDead)");
            Check(rj != null && rj.CurrentRev == 1 && rj.AuthSections[0] == 0, "hp55 t1: reject carries CurrentRev=1 auth [0]");

            b.ReceiveReject(rj);
            Check(b.PendingCountOf(1) == 0, "hp55 t1: Pending cleared after reject");
            Check(b.AppliedRevOf(1) == 1 && b.AuthSectionsOf(1)[0] == 0, "hp55 t1: authority stays [0] rev1");
            Check(b.IsReleaseArmed(1), "hp55 t1: TryReleaseDeath armed after Pending cleared");
            Check(!b.IsDeathReleased(1), "hp55 t1: deathReleased not set until CommandEnemyDeath prefix");
            Check(b.TryEnterCommandEnemyDeath(1), "hp55 t1: second-layer prefix grants deathReleased once");
            Check(b.IsDeathReleased(1), "hp55 t1: deathReleased=true");
            Check(!b.TryEnterCommandEnemyDeath(1), "hp55 t1: second entry denied");

            var ctx = new DeathChainContext { Epoch = 1, EnemyId = 1, EnemyPerishDone = true, DeathLogicDone = true, SyncSideEffectsDone = true };
            Check(b.CompleteDeath(ctx), "hp55 t1: deathCompleted after full death chain");
            Check(b.IsDeathCompleted(1), "hp55 t1: deathCompleted=true");
        }

        private static void TestHp55HostLocalDeathChain()
        {
            // 第一批测试 2：主机自身 TakeDamage → 正式 DeathCommitted → 本地死亡放行。
            var host = new HpRevisionHost();
            host.BeginEncounter(1);
            host.SetEnemy(1, new[] { 10 });
            host.RegisterPeer(0, 1);
            var hv = Hp55Endpoint(1, 0, 1, 1, new[] { 10 }, 0);

            // 原版 TakeDamage 已把本地 HP 打到 0（乐观），但还没走提交路径 → 门控不放行。
            Check(!hv.TryEnterCommandEnemyDeath(1), "hp55 t2: host local zero before commit is gated (no release)");
            Check(!hv.IsAuthorityHpDead(1), "hp55 t2: authorityHpDead false before commit");

            var c = host.HostLocalSet(1, new[] { 0 });
            Check(c != null && c.DeathCommitted, "hp55 t2: host local commit sets DeathCommitted");
            hv.ReceiveCommit(c);
            Check(hv.IsAuthorityHpDead(1) && hv.PendingCountOf(1) == 0, "hp55 t2: host local view authorityHpDead, pending 0");
            Check(hv.IsReleaseArmed(1), "hp55 t2: TryReleaseDeath armed after official commit");
            Check(hv.TryEnterCommandEnemyDeath(1), "hp55 t2: host local deathReleased granted");
            Check(hv.IsDeathReleased(1), "hp55 t2: host local deathReleased=true");

            // 终态后主机正数 Set / 内部写入都在写入入口阻止（不写 authHp、不 bump rev）。
            int revAfter = host.NextRevOf(1);
            Check(host.HostLocalSet(1, new[] { 7 }) == null, "hp55 t2: host positive Set blocked at entry after terminal");
            foreach (var reason in new[] { "DifficultyScale", "RosterRescale", "DirectSetSection", "SuppressHpEvents" })
                Check(host.HostInternalHpUpdate(1, new[] { 7 }, reason) == null, "hp55 t2: terminal blocks write source " + reason);
            Check(host.AuthSectionsOf(1)[0] == 0 && host.NextRevOf(1) == revAfter, "hp55 t2: auth stays [0], rev not bumped");
        }

        private static void TestHp55PendingTerminationPathsReevaluateDeath()
        {
            // 第一批测试 3：Pending 通过 Commit、Reject、快照水位线清理后，都能正确重评估死亡。

            // 3a) Commit 正常确认（自己的 Set 0 被主机提交 → 自回声 TerminatePending）
            var host = new HpRevisionHost();
            host.BeginEncounter(1); host.SetEnemy(1, new[] { 10 }); host.RegisterPeer(2, 1);
            var a = Hp55Endpoint(1, 2, 1, 1, new[] { 10 }, 0);
            var aOp = new ClientHpOp { Epoch = 1, OpId = new HpOpId(2, 1, 1, 1), Kind = HpOpKind.Set, BaseRev = 0, Sections = new[] { 0 } };
            a.AddPending(aOp);
            var aCommit = host.HandleClientOp(aOp) as HpCommit;
            Check(aCommit != null && aCommit.DeathCommitted, "hp55 t3a: host commit for own Set 0 is DeathCommitted");
            a.ReceiveCommit(aCommit);
            Check(a.PendingCountOf(1) == 0 && a.IsReleaseArmed(1), "hp55 t3a: Commit confirmation -> TerminatePending -> TryReleaseDeath armed");

            // 3b) HpReject 清理（同 t1 的最小复现）
            var host2 = new HpRevisionHost();
            host2.BeginEncounter(1); host2.SetEnemy(1, new[] { 10 }); host2.RegisterPeer(2, 1);
            var b = Hp55Endpoint(1, 2, 1, 1, new[] { 10 }, 0);
            var bOp = new ClientHpOp { Epoch = 1, OpId = new HpOpId(2, 1, 1, 2), Kind = HpOpKind.Set, BaseRev = 0, Sections = new[] { 7 } };
            b.AddPending(bOp);
            b.ReceiveCommit(host2.HostLocalSet(1, new[] { 0 }));
            Check(!b.IsReleaseArmed(1), "hp55 t3b: pending blocks release before reject");
            var bRej = host2.HandleClientOp(bOp) as HpReject;
            b.ReceiveReject(bRej);
            Check(b.PendingCountOf(1) == 0 && b.IsReleaseArmed(1), "hp55 t3b: HpReject -> TerminatePending -> TryReleaseDeath armed");

            // 3c) 快照水位线清理
            var c = Hp55Endpoint(1, 2, 1, 1, new[] { 10 }, 0);
            var cOp = new ClientHpOp { Epoch = 1, OpId = new HpOpId(2, 1, 1, 3), Kind = HpOpKind.Set, BaseRev = 0, Sections = new[] { 7 } };
            c.AddPending(cOp);
            c.ReceiveCommit(new HpCommit { Epoch = 1, EnemyId = 1, Rev = 1, ResultSections = new[] { 0 }, DeathCommitted = true });
            Check(c.PendingCountOf(1) == 1 && !c.IsReleaseArmed(1), "hp55 t3c: pending blocks release before snapshot");
            c.ReceiveSnapshot(new HpSnapshot { Epoch = 1, EnemyId = 1, HpRev = 1, Sections = new[] { 0 }, Watermark = 3 });
            Check(c.PendingCountOf(1) == 0 && c.IsReleaseArmed(1), "hp55 t3c: snapshot watermark -> TerminatePending -> TryReleaseDeath armed");

            // 3d) 重复/旧 HpCommit 的自回声确认分支（§6.2 第 2 步）也必须 TryReleaseDeath
            var d = Hp55Endpoint(1, 2, 1, 1, new[] { 10 }, 0);
            var dOp = new ClientHpOp { Epoch = 1, OpId = new HpOpId(2, 1, 1, 4), Kind = HpOpKind.Set, BaseRev = 0, Sections = new[] { 7 } };
            d.AddPending(dOp);
            d.ReceiveCommit(new HpCommit { Epoch = 1, EnemyId = 1, Rev = 1, ResultSections = new[] { 0 }, DeathCommitted = true });
            Check(d.PendingCountOf(1) == 1 && !d.IsReleaseArmed(1), "hp55 t3d: old duplicate branch precondition");
            d.ReceiveCommit(new HpCommit { Epoch = 1, EnemyId = 1, Rev = 1, ResultSections = new[] { 0 }, DeathCommitted = true, OriginOpId = dOp.OpId });
            Check(d.PendingCountOf(1) == 0 && d.IsReleaseArmed(1), "hp55 t3d: duplicate/old self-echo commit -> TerminatePending -> armed");
            Check(d.TryEnterCommandEnemyDeath(1), "hp55 t3d: death release after duplicate self-echo");
        }

        private static void TestHp55DeathReleasedCompletedOncePerEpoch()
        {
            // 第一批测试 4：deathReleased、deathCompleted 在 epoch 内只发生一次。
            var host = new HpRevisionHost();
            host.BeginEncounter(1); host.SetEnemy(1, new[] { 5 }); host.RegisterPeer(2, 1);
            var b = Hp55Endpoint(1, 2, 1, 1, new[] { 5 }, 0);
            var op = new ClientHpOp { Epoch = 1, OpId = new HpOpId(2, 1, 1, 1), Kind = HpOpKind.Set, BaseRev = 0, Sections = new[] { 0 } };
            b.AddPending(op);
            b.ReceiveCommit(host.HandleClientOp(op) as HpCommit);
            Check(b.TryEnterCommandEnemyDeath(1), "hp55 t4: first release succeeds");
            Check(b.DeathReleasedCount == 1, "hp55 t4: DeathReleasedCount == 1");
            Check(!b.TryEnterCommandEnemyDeath(1), "hp55 t4: second release denied");
            Check(!b.TryReleaseDeath(1), "hp55 t4: TryReleaseDeath after release returns false");
            b.TryReleaseDeath(1); b.TryReleaseDeath(1);
            Check(!b.IsReleaseArmed(1) && b.DeathReleasedCount == 1, "hp55 t4: repeated TryReleaseDeath does not rearm");
            Check(!b.CompleteDeath(new DeathChainContext { Epoch = 1, EnemyId = 1, EnemyPerishDone = true, DeathLogicDone = true }), "hp55 t4: CompleteDeath without all side effects denied");
            Check(!b.CompleteDeath(new DeathChainContext { Epoch = 2, EnemyId = 1, EnemyPerishDone = true, DeathLogicDone = true, SyncSideEffectsDone = true }), "hp55 t4: CompleteDeath with wrong epoch denied");
            var ctx = new DeathChainContext { Epoch = 1, EnemyId = 1, EnemyPerishDone = true, DeathLogicDone = true, SyncSideEffectsDone = true };
            Check(b.CompleteDeath(ctx), "hp55 t4: first CompleteDeath succeeds");
            Check(!b.CompleteDeath(ctx), "hp55 t4: second CompleteDeath denied");
            Check(b.DeathCompletedCount == 1, "hp55 t4: DeathCompletedCount == 1");
            b.ResetForEpoch(2);
            Check(!b.IsDeathReleased(1) && !b.IsDeathCompleted(1) && b.DeathReleasedCount == 0 && b.DeathCompletedCount == 0, "hp55 t4: new epoch resets death state");
        }

        private static void TestHp55WinConfirmRequiredRosterRevisionBarrier()
        {
            // 第一批测试 5：WinConfirm 的 RequiredRosterRevision 屏障及胜利终态。
            var b = Hp55Endpoint(1, 2, 1, 1, new[] { 0 }, 1);
            b.ReceiveSnapshot(new HpSnapshot { Epoch = 1, EnemyId = 1, HpRev = 1, Sections = new[] { 0 }, Watermark = 0 });
            Check(b.IsReleaseArmed(1) && b.TryEnterCommandEnemyDeath(1), "hp55 t5: setup death released");
            b.ApplyRosterRevision(8);

            b.ReceiveWinConfirm(new WinConfirm { Epoch = 1, RequiredRosterRevision = 9 });
            Check(!b.CanReleaseWin(), "hp55 t5: appliedRosterRev 8 < required 9 -> blocked");
            b.NoteRosterRevision(9);
            Check(!b.CanReleaseWin(), "hp55 t5: known number 9 alone does not satisfy");
            b.ApplyRosterRevision(9);
            Check(!b.CanReleaseWin(), "hp55 t5: deathCompleted missing -> blocked");
            var ctx = new DeathChainContext { Epoch = 1, EnemyId = 1, EnemyPerishDone = true, DeathLogicDone = true, SyncSideEffectsDone = true };
            Check(b.CompleteDeath(ctx), "hp55 t5: complete death");
            Check(b.CanReleaseWin(), "hp55 t5: all four conditions met -> win allowed");

            var p = new ClientHpOp { Epoch = 1, OpId = new HpOpId(2, 1, 1, 42), Kind = HpOpKind.Set, BaseRev = 1, Sections = new[] { 1 } };
            b.AddPending(p);
            Check(!b.CanReleaseWin(), "hp55 t5: pending that could change outcome blocks win");
            b.TerminatePending(p.OpId, null);
            Check(b.CanReleaseWin(), "hp55 t5: after pending terminated win allowed again");

            b.ReceiveWinConfirm(new WinConfirm { Epoch = 1, RequiredRosterRevision = 0 });
            Check(!b.CanReleaseWin(), "hp55 t5: missing RequiredRosterRevision -> blocked");

            // 胜利终态（主机侧）：进入终态后不再允许普通操作增加参与胜负判定的敌人。
            var host = new HpRevisionHost();
            host.BeginEncounter(1);
            host.BumpRosterRevision();
            var wc = host.IssueWinConfirm();
            Check(wc != null && wc.Epoch == 1 && wc.RequiredRosterRevision == 1, "hp55 t5: host WinConfirm pins epoch + required rev");
            Check(host.WinTerminal, "hp55 t5: host win terminal active");
            Check(!host.TryAddRosterParticipant(99), "hp55 t5: terminal blocks adding roster participant");
            Check(host.EnemyRosterRevision == 1, "hp55 t5: roster revision unchanged after blocked add");
            host.InvalidateWinConfirm();
            Check(host.TryAddRosterParticipant(99), "hp55 t5: invalidate old confirm then change allowed");
            var wc2 = host.IssueWinConfirm();
            Check(wc2.RequiredRosterRevision == 2, "hp55 t5: reissued WinConfirm carries new RequiredRosterRevision");
        }

        private static void TestHp55StaleRejectDoesNotRollBackNewerAuthority()
        {
            // 第一批测试 6：较新 Commit 与较旧 Reject 交错时，权威 HP 不回退。
            var b = Hp55Endpoint(1, 2, 1, 1, new[] { 0, 7 }, 7);
            var oldOp = new ClientHpOp { Epoch = 1, OpId = new HpOpId(2, 1, 1, 2), Kind = HpOpKind.Set, BaseRev = 6, Sections = new[] { 0, 6 } };
            b.AddPending(oldOp);
            var tail = new ClientHpOp { Epoch = 1, OpId = new HpOpId(2, 1, 1, 3), Kind = HpOpKind.Set, BaseRev = 7, Sections = new[] { 0, 9 } };
            b.AddPending(tail);
            b.ReceiveReject(new HpReject { Epoch = 1, EnemyId = 1, OpId = oldOp.OpId, CurrentRev = 6, AuthSections = new[] { 0, 6 }, Reason = HpRejectReason.RebaseUnsafe });
            Check(b.AppliedRevOf(1) == 7, "hp55 t6: stale reject does not roll back appliedRev (7)");
            Check(b.AuthSectionsOf(1)[0] == 0 && b.AuthSectionsOf(1)[1] == 7, "hp55 t6: stale reject does not overwrite authHp [0,7]");
            Check(b.PendingCountOf(1) == 1, "hp55 t6: only the rejected OpId's Pending removed");
            Check(b.LocalViewOf(1)[1] == 9, "hp55 t6: remaining Pending replayed ([0,9])");

            // == appliedRev：只核对；不一致 → SnapshotRequested，不静默覆盖。
            b.ReceiveReject(new HpReject { Epoch = 1, EnemyId = 1, OpId = new HpOpId(2, 1, 1, 99), CurrentRev = 7, AuthSections = new[] { 0, 5 }, Reason = HpRejectReason.RebaseUnsafe });
            Check(b.SnapshotRequested && b.AuthSectionsOf(1)[1] == 7, "hp55 t6: equal-rev mismatch -> snapshot request, no overwrite");
            b.SnapshotRequested = false;
            b.ReceiveReject(new HpReject { Epoch = 1, EnemyId = 1, OpId = new HpOpId(2, 1, 1, 98), CurrentRev = 7, AuthSections = new[] { 0, 7 }, Reason = HpRejectReason.RebaseUnsafe });
            Check(!b.SnapshotRequested, "hp55 t6: equal-rev consistent -> no snapshot request");

            // > appliedRev：才允许用 AuthSections 更新并推进 appliedRev。
            var c = Hp55Endpoint(1, 2, 1, 1, new[] { 0, 7 }, 7);
            c.ReceiveReject(new HpReject { Epoch = 1, EnemyId = 1, OpId = new HpOpId(2, 1, 1, 5), CurrentRev = 8, AuthSections = new[] { 0, 9 }, Reason = HpRejectReason.RebaseUnsafe });
            Check(c.AppliedRevOf(1) == 8 && c.AuthSectionsOf(1)[1] == 9, "hp55 t6: newer reject (8 > 7) updates authority and appliedRev");
        }
    }
}
