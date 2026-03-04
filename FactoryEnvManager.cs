using System.Collections.Generic;
using System.Text;
using UnityEngine;

/// <summary>
/// 공장 전체의 Spawner / Tunnel을 스캔해서
/// - nodeId 기준으로 상태(State, Q, Capacity)를 모으고
/// - nodeId 기준 그래프(인접 리스트)를 만든다.
/// + 터널의 FAULT 진입/탈출을 감지해서 고장 리워드(테스트용)를 관리한다.
/// + PDF 수식 기반의 "글로벌 보상 R_total"을 계산해 테스트 로그를 출력한다.
/// + (추가) 의사결정 시점마다 관찰 윈도우 T 동안 PL/QD/FT/BT를 샘플링해서
///   윈도우 단위 리워드를 계산할 수 있다.
/// 나중에 RL / Python 브릿지에서 이 매니저만 바라보면 됨.
/// </summary>
public class FactoryEnvManager : MonoBehaviour
{
    // ===================== Scenario Reward Decay (Multiply) =====================
    [Header("Scenario Reward Decay (Multiply)")]
    [Tooltip("시나리오 진행 시간이 길어질수록 최종 reward를 곱감쇄할지")]
    public bool useScenarioRewardDecay = true;

    public enum ScenarioTimeSource
    {
        ScaledTime,
        UnscaledTime,
        FixedTime,
        StepCount
    }

    [Tooltip("Scenario reward decay에 사용할 시간 기준")]
    public ScenarioTimeSource scenarioRewardTimeSource = ScenarioTimeSource.ScaledTime;

    [Tooltip("StepCount 모드에서 사용: RL step 1회당 시뮬레이션 시간(초)")]
    public float scenarioRewardSecondsPerStep = 1f;

    [Tooltip("감쇄 강도 k. factor = exp(-k * elapsedSeconds). (예: 0.01~0.03)")]
    public float scenarioRewardDecayK = 0.02f;

    [Tooltip("감쇄 계수의 최소값(0으로 수렴 방지). 예: 0.1")]
    public float minScenarioRewardFactor = 0.1f;

    [Tooltip("감쇄 디버그 로그")]
    public bool debugScenarioRewardDecay = true;

    // 내부 상태: '현재 시나리오' 시작 시각
    private int _activeScenarioIndexForDecay = -1;
    private float _activeScenarioStartTime = 0f;


    [Header("Scenario A SR Reward (E-q / K-p)")]
    [Tooltip("SR(T) = max(0, E-q) or max(0, K-p). SR_raw = SR(T) * srPerUnit, SR~ = clamp01(SR_raw / maxSR)")]

    // ===================== Scenario A: Spawner HOLD snapshot (E/K and q/p) =====================

    // 관찰 윈도우가 "어느 step에서 시작됐는지" 고정 저장 (토큰)
    // ✅ 전역 step (수리 시작 호출 횟수)
    private int _scenarioAGlobalStep = 0;

    // ✅ "관찰 시작 시점"이 속한 시나리오/로컬스텝 티켓
    private int _scenarioAIndexTicketAtObsStart = -1;      // 1,2,3... (시나리오 번호)
    private int _scenarioALocalStepTicketAtObsStart = -1;  // 1,2,3 (시나리오 내부 스텝)
    // ===================== Scenario PL rate tracking =====================
    [Header("Scenario PL Rate (for logging)")]
    public bool useScenarioPlRate = true;

    [Tooltip("true면 Time.unscaledTime 사용(배속 영향 X). false면 Time.time 사용(배속 영향 O)")]
    public bool scenarioPlUseUnscaledTime = false;

    // 시나리오 시작 스냅샷
    private int _scenarioExitAtStart = 0;
    private float _scenarioTimeAtStart = 0f;
    private int _activeScenarioIndex = -1;
    // ===== Gate release reward (gate nodes: 1,9,17,25,33) =====
    [Header("Gate Release Reward (static impact * gate unblock event)")]
    public bool useGateReleaseReward = true;

    [Tooltip("게이트가 BLOCKED->PASSABLE로 풀릴 때 주는 보상 가중치")]
    public float wGateRelease = 1.0f;

    [Tooltip("정적 영향도(도달가능 터널수) 정규화 최대값. 전체 터널수 정도로 두세요.")]
    public float maxGateImpact = 35f;

    [Tooltip("step1=1.0, step2=0.8, step3=0.1")]
    public float stepWeight1 = 1.0f;
    public float stepWeight2 = 0.8f;
    public float stepWeight3 = 0.1f;

    // 게이트 노드들
    private readonly int[] _gateNodeIds = new int[] { 1, 9, 17, 25, 33 };

    // gateId -> 정적 영향도(해당 gate에서 도달 가능한 터널 수)
    private Dictionary<int, int> _impactSizeByGate = new Dictionary<int, int>();

    // 관찰 시작 gate 상태 스냅샷: gateId -> wasBlocked
    private Dictionary<int, bool> _gateBlockedAtObsStart = new Dictionary<int, bool>();

    // 디버그/전송용
    private float _lastWindowGateReleaseAbs = 0f;
    private float _lastWindowGateReleaseNorm = 0f;
    public float GetLastWindowGateReleaseAbs() => _lastWindowGateReleaseAbs;
    public float GetLastWindowGateReleaseNorm() => _lastWindowGateReleaseNorm;


    // spawnerId(nodeId) -> 정적 영향도(도달 가능한 터널 수)
    private Dictionary<int, int> _impactSizeBySpawner = new Dictionary<int, int>();

    // 관찰 시작 스포너 상태 스냅샷: spawnerId -> wasHold
    private Dictionary<int, bool> _spawnerHoldAtObsStart = new Dictionary<int, bool>();

    // 디버그/전송용
    private float _lastWindowSpawnerReleaseAbs = 0f;   // 정적 영향도 합(원값)
    private float _lastWindowSpawnerReleaseNorm = 0f;  // 정규화
    public float GetLastWindowSpawnerReleaseAbs() => _lastWindowSpawnerReleaseAbs;
    public float GetLastWindowSpawnerReleaseNorm() => _lastWindowSpawnerReleaseNorm;

    // 시나리오 끝 요약(한번만 소비)
    private bool _hasScenarioSummary = false;
    private int _lastScenarioIndex = -1;
    private float _lastScenarioPlRate = 0f;
    private float _lastScenarioElapsed = 0f;
    private int _lastScenarioDeltaExit = 0;
    // ===================== Affected (Spawner reachability) =====================
    [Header("Affected (Spawner reachability) for reward")]
    [Tooltip("스포너 reachability 기반 affected를 리워드에 반영할지")]
    public bool useAffectedInReward = true;

    [Tooltip("Affected 변화량을 BT(=RB) 변화량에 섞는 비율 α")]
    public float affectedToBtWeight = 1.0f;

    private int _affectedBlockedAtObsStart = 0;

    [Tooltip("Affected 정규화 최대값(대략 터널 개수). 35면 35로 둬도 됨")]
    public float maxAffected = 35f;

    // 관찰 윈도우 시작/끝 스냅샷
    private int _affectedAtObsStart = 0;

    // 디버그/전송용 (필요하면 getter도 추가)
    private float _lastWindowAffectedAbs = 0f;
    private float _lastWindowAffectedNorm = 0f;
    // ===================== Affected (Spawner reachability) =====================
    private HashSet<int> _affectedTunnels = new HashSet<int>(); // 스포너에서 도달 가능한 "터널" nodeId 집합
    public int AffectedTunnelCount => _affectedTunnels.Count;
    // gateId -> 해당 gate에서 도달 가능한 "터널 nodeId" 집합(정적)
    private Dictionary<int, HashSet<int>> _downstreamTunnelsByGate = new Dictionary<int, HashSet<int>>();

    // 관찰 시작 스냅샷: gateId -> downstreamBlockedCountAtStart
    private Dictionary<int, int> _gateDownstreamBlockedAtObsStart = new Dictionary<int, int>();

    private bool IsAffectedTunnelId(int nodeId)
    {
        return _affectedTunnels.Contains(nodeId);
    }

    public float GetLastWindowAffectedAbs() => _lastWindowAffectedAbs;
    public float GetLastWindowAffectedNorm() => _lastWindowAffectedNorm;

    float NowTime() => scenarioPlUseUnscaledTime ? Time.unscaledTime : Time.time;

    float ScenarioTimeNow()
    {
        switch (scenarioRewardTimeSource)
        {
            case ScenarioTimeSource.UnscaledTime:
                return Time.unscaledTime;
            case ScenarioTimeSource.FixedTime:
                return Time.fixedTime;
            case ScenarioTimeSource.StepCount:
                return _scenarioAGlobalStep * Mathf.Max(0.001f, scenarioRewardSecondsPerStep);
            case ScenarioTimeSource.ScaledTime:
            default:
                return Time.time;
        }
    }

    float ObservationTimeNow()
    {
        switch (observationTimeSource)
        {
            case ObservationTimeSource.UnscaledTime:
                return Time.unscaledTime;
            case ObservationTimeSource.FixedTime:
                return Time.fixedTime;
            case ObservationTimeSource.ScaledTime:
            default:
                return Time.time;
        }
    }

    public float GetObservationTimeNow() => ObservationTimeNow();

    public bool TryConsumeScenarioSummary(
        out int scenarioIndex, out float plRate, out float elapsed, out int deltaExit)
    {
        if (!_hasScenarioSummary)
        {
            scenarioIndex = -1; plRate = 0f; elapsed = 0f; deltaExit = 0;
            return false;
        }

        scenarioIndex = _lastScenarioIndex;
        plRate = _lastScenarioPlRate;
        elapsed = _lastScenarioElapsed;
        deltaExit = _lastScenarioDeltaExit;

        _hasScenarioSummary = false; // ✅ 한번만 소비
        return true;
    }
    // 최근 관찰 윈도우에서 계산된 PL(T)와 정규화된 PL~
    private float _lastWindowPlT = 0f;
    private float _lastWindowPlNorm = 0f;

    // ✅ 추가: 최근 관찰 윈도우 QD/BT/SR (원값 + 정규화)
    private float _lastWindowQdAbs = 0f;
    private float _lastWindowBtAbs = 0f;
    private float _lastWindowSrT = 0f;

    private float _lastWindowQdNorm = 0f;
    private float _lastWindowBtNorm = 0f;
    private float _lastWindowSrNorm = 0f;


    // ✅ 시나리오별 E/K 저장 (관찰이 겹쳐도 안전하게)
    private Dictionary<int, int> _holdEByScenario = new Dictionary<int, int>(); // scenarioIndex -> E
    private Dictionary<int, int> _holdKByScenario = new Dictionary<int, int>(); // scenarioIndex -> K

    [Header("Scenario A HOLD Snapshot Debug")]
    [Tooltip("Scenario A에서 step1/2에 대해 (E,q) (K,p) 저장/로그 출력")]
    public bool debugScenarioAHoldSnapshots = true;


    // step 시작 HOLD (E, K)
    private int _holdAtStep1Start = -1;   // E
    private int _holdAtStep2Start = -1;   // K

    // observation 끝 HOLD (q, p)
    private int _holdAtStep1ObsEnd = -1;  // q
    private int _holdAtStep2ObsEnd = -1;  // p

    /// <summary>
    /// 현재 spawner HOLD 개수만 센다 (Spawner는 RUN/HOLD만 존재)
    /// </summary>
    private int CountSpawnerHoldNow(out int totalSpawnerCount)
    {
        int holdCount = 0;
        totalSpawnerCount = 0;

        if (spawners == null) return 0;

        foreach (var sp in spawners)
        {
            if (sp == null) continue;
            totalSpawnerCount++;

            if (sp.IsHold) holdCount++;
        }

        return holdCount;
    }
    // nodeId 기준으로 "이 노드를 통과 가능한가" 결정
    private bool IsPassableNode(int nodeId)
    {
        if (!nodes.TryGetValue(nodeId, out var n)) return false;

        // 스포너는 시작점/통과점으로 항상 허용
        if (n.isSpawner) return true;

        var t = n.tunnel;
        if (t == null) return false;

        // 권장 규칙:
        // - FAULT, HOLD 는 통과 불가
        // - RUN, HALF_HOLD 는 통과 가능
        var st = t.State;
        if (st == TunnelController.TunnelState.FAULT) return false;
        if (st == TunnelController.TunnelState.HOLD) return false;

        return true; // RUN, HALF_HOLD
    }

    // 현재 시점에서 affected(=스포너에서 도달 불가한 터널 노드) 개수
    private int CountAffectedNow()
    {
        HashSet<int> reachable = new HashSet<int>();
        Queue<int> q = new Queue<int>();

        // 시작점: 모든 스포너 노드
        if (spawners != null)
        {
            foreach (var sp in spawners)
            {
                if (sp == null) continue;
                int sid = sp.nodeId;
                if (sid < 0) continue;
                if (!nodes.ContainsKey(sid)) continue;

                if (reachable.Add(sid))
                    q.Enqueue(sid);
            }
        }

        // BFS
        while (q.Count > 0)
        {
            int cur = q.Dequeue();

            // 현재 노드가 막혀 있으면 여기서 확장 중단
            if (!IsPassableNode(cur)) continue;

            if (!adjacency.TryGetValue(cur, out var nexts)) continue;

            foreach (var nxt in nexts)
            {
                if (nxt < 0) continue;
                if (!nodes.ContainsKey(nxt)) continue;

                if (reachable.Add(nxt))
                    q.Enqueue(nxt);
            }
        }

        // affected = "터널 노드 중 reachable이 아닌 것"
        int affected = 0;
        foreach (var kv in nodes)
        {
            var n = kv.Value;
            if (n.isSpawner) continue; // 터널만 카운트
            if (!reachable.Contains(n.nodeId))
                affected++;
        }

        return affected;
    }

    /// <summary>
    /// (외부에서) 시나리오 A 시작 시점에 호출해주면 깔끔함.
    /// 안 불러도 동작은 하지만, 이전 값이 남아있을 수 있어서 추천.
    /// </summary>
    public void ResetScenarioAHoldTracking()
    {
        _scenarioAGlobalStep = 0;

        _scenarioAIndexTicketAtObsStart = -1;
        _scenarioALocalStepTicketAtObsStart = -1;

        _holdAtStep1Start = _holdAtStep2Start = -1;
        _holdAtStep1ObsEnd = _holdAtStep2ObsEnd = -1;

        _holdEByScenario.Clear();
        _holdKByScenario.Clear();

        _hasPrevPlNormForReward = false;
        _prevPlNormForReward = 0f;
    }


    /// <summary>
    /// ✅ 수리 시작(=step 시작) 알림.
    /// RepairTaskManager에서 "수리 시작 순간"에 1번만 호출하면 됨.
    /// </summary>
    public void NotifyRepairStart(int nodeId = -1)
    {
        // ✅ 전역 step 증가
        _scenarioAGlobalStep++;

        // ✅ 3스텝=1시나리오로 묶기
        int scenarioIndex = ((_scenarioAGlobalStep - 1) / 3) + 1;         // 1,2,3...
        int localStep = ((_scenarioAGlobalStep - 1) % 3) + 1;         // 1,2,3
        if (useScenarioPlRate && localStep == 1)
        {
            _activeScenarioIndex = scenarioIndex;
            _scenarioExitAtStart = _globalExitCount;
            _scenarioTimeAtStart = NowTime();
        }

        int totalSp;
        int holdNow = CountSpawnerHoldNow(out totalSp);
        // ✅ 시나리오 감쇄 시작 시각 세팅: 해당 시나리오의 첫 수리 시작(localStep==1) 순간을 t0로 잡음
        if (useScenarioRewardDecay && localStep == 1)
        {
            _activeScenarioIndexForDecay = scenarioIndex;
            _activeScenarioStartTime = ScenarioTimeNow();

            if (debugScenarioRewardDecay)
            {
                Debug.Log($"[ScenarioDecay][Start] scenario={_activeScenarioIndexForDecay} t0={_activeScenarioStartTime:F2}");
            }
        }

        if (debugScenarioAHoldSnapshots)
        {
            Debug.Log(
                $"[ScenarioA][StepStart] globalStep={_scenarioAGlobalStep} " +
                $"scenario={scenarioIndex} localStep={localStep} nodeId={nodeId} | " +
                $"HOLD={holdNow}, totalSpawner={totalSp}"
            );
        }

        // ✅ 각 "시나리오의 1번째/2번째 스텝"에만 E/K 저장
        if (localStep == 1)
        {
            _holdAtStep1Start = holdNow;        // (디버그용) E
            _holdEByScenario[scenarioIndex] = holdNow; // ✅ 시나리오별 E
        }
        else if (localStep == 2)
        {
            _holdAtStep2Start = holdNow;        // (디버그용) K
            _holdKByScenario[scenarioIndex] = holdNow; // ✅ 시나리오별 K
        }
        // localStep == 3 은 아무것도 안함 (너가 말한대로 1/2만 적용)
    }


    /// <summary>
    /// observation 종료 순간에서 HOLD를 저장하고 (E-q / K-p) 계산.
    /// ✅ 음수면 0 처리.
    /// ✅ localStep=1이면 E-q, localStep=2이면 K-p, localStep=3이면 0.
    /// 반환: 이번 관찰이 기여하는 holdDelta (>=0)
    /// </summary>
    private int CaptureScenarioAHoldAtObservationEndAndLog()
    {
        int scenarioIndex = _scenarioAIndexTicketAtObsStart;
        int localStep = _scenarioALocalStepTicketAtObsStart;

        // 관찰 시작 티켓이 없으면 무시
        if (scenarioIndex <= 0 || localStep <= 0)
            return 0;

        // step1/2만 적용
        if (localStep != 1 && localStep != 2)
            return 0;

        int totalSp;
        int holdNow = CountSpawnerHoldNow(out totalSp);

        int startHold = -1;

        if (localStep == 1)
        {
            _holdAtStep1ObsEnd = holdNow; // q

            // ✅ 시나리오별 E 가져오기
            if (!_holdEByScenario.TryGetValue(scenarioIndex, out startHold))
                startHold = -1;

            int mult = (startHold >= 0) ? Mathf.Max(0, startHold - _holdAtStep1ObsEnd) : 0; // ✅ 음수면 0

            if (debugScenarioAHoldSnapshots)
            {
                Debug.Log($"[ScenarioA][ObsEnd] scenario={scenarioIndex} localStep=1 | " +
                        $"E={startHold}, q={_holdAtStep1ObsEnd}, (E-q)={mult} | " +
                        $"HOLD={holdNow}, totalSpawner={totalSp}");
            }

            return mult;
        }
        else // localStep == 2
        {
            _holdAtStep2ObsEnd = holdNow; // p

            // ✅ 시나리오별 K 가져오기
            if (!_holdKByScenario.TryGetValue(scenarioIndex, out startHold))
                startHold = -1;

            int mult = (startHold >= 0) ? Mathf.Max(0, startHold - _holdAtStep2ObsEnd) : 0; // ✅ 음수면 0

            if (debugScenarioAHoldSnapshots)
            {
                Debug.Log($"[ScenarioA][ObsEnd] scenario={scenarioIndex} localStep=2 | " +
                        $"K={startHold}, p={_holdAtStep2ObsEnd}, (K-p)={mult} | " +
                        $"HOLD={holdNow}, totalSpawner={totalSp}");
            }

            return mult;
        }
    }




    [Header("Simulation Speed Control")]
    [Tooltip("시뮬레이션 시간 배속 (1 = 실시간)")]
    public float simulationTimeScale = 1f;

    // ==== Singleton (편의용) ====
    public static FactoryEnvManager Instance { get; private set; }

    [Header("Debug / PL Logs")]
    [Tooltip("관찰 윈도우가 끝날 때 PL(T) 값을 로그로 출력할지 여부")]
    public bool debugLogWindowPl = true;

    [Header("Scene References (비워두면 자동 찾기)")]
    public ProductSpawner[] spawners;
    public TunnelController[] tunnels;

    // 즉시형 글로벌 리워드용: 지난 로그 시점의 sink throughput 저장
    private Dictionary<TunnelController, int> _prevSinkExitCountsInstant
        = new Dictionary<TunnelController, int>();

    // nodeId -> NodeData
    private Dictionary<int, NodeData> nodes = new Dictionary<int, NodeData>();

    // nodeId -> 나가는 child nodeId 리스트 (그래프 인접 리스트)
    private Dictionary<int, List<int>> adjacency = new Dictionary<int, List<int>>();

    // 각 터널의 "이전 프레임 상태"를 기억해서 Fault 진입/탈출을 감지
    private Dictionary<TunnelController, TunnelController.TunnelState> _lastTunnelStates
        = new Dictionary<TunnelController, TunnelController.TunnelState>();

    // ===== 테스트용 고장 리워드 관리 (Fault별 점수) =====
    [Header("Fault Reward (테스트용, per-tunnel)")]
    [Tooltip("고장 발생 시 부여할 최소 리워드")]
    public float minFaultReward = 1f;

    [Tooltip("고장 발생 시 부여할 최대 리워드")]
    public float maxFaultReward = 5f;

    // 고장난 터널 -> 리워드 점수
    private Dictionary<TunnelController, float> faultRewards
        = new Dictionary<TunnelController, float>();

    [Header("RL Reward (Global, Next-week Formula / Test)")]
    [Tooltip("R_total을 주기적으로 로그 출력할지 여부")]
    public bool debugLogGlobalReward = true;

    [Tooltip("글로벌 리워드 로그 주기(초, 즉시형 인스턴트 리워드)")]
    public float globalRewardLogInterval = 1f;

    private float _nextGlobalRewardLogTime = 0f;

    [Header("Reward Weights (w1~w6)")]
    [Tooltip("생산량 PL~의 가중치 (좋은 항, +)")]
    public float w1_PL = 1f;

    [Tooltip("큐 변화량 |QD(st+1)-QD(st)| 의 가중치 (좋은 항, +)")]
    public float w2_QD = 1f;

    [Tooltip("블로킹 변화량 |BT(st+1)-BT(st)| 의 가중치 (좋은 항, +)")]
    public float w4_BT = 1f;

    [Tooltip("SR~ 가중치 (+)")]
    public float w7_SR = 1f;

    [Tooltip("에너지 EC~의 가중치 (나쁜 항, -)")]
    public float w5_EC = 0f;

    [Tooltip("로봇 운용비 RO~의 가중치 (나쁜 항, -)")]
    public float w6_RO = 0f;

    [Header("Reward Normalizers (max 값 가정)")]
    [Tooltip("PL 정규화용 최대값 (예: 시간 T 동안 가능한 최대 생산량)")]
    public float maxPL = 1f;

    [Tooltip("QD 변화량 정규화용 최대값 (예: |QD(st+1)-QD(st)|의 최댓값 가정)")]
    public float maxQD = 10f;

    [Tooltip("BT 변화량 정규화용 최대값 (예: |BT(st+1)-BT(st)|의 최댓값 가정)")]
    public float maxBT = 5f;

    [Tooltip("EC 정규화용 최대값 (에너지)")]
    public float maxEC = 1f;

    [Tooltip("RO 정규화용 최대값 (로봇 운용비)")]
    public float maxRO = 1f;

    [Header("Reward Shaping")]
    [Tooltip("Use delta PL_norm (current - previous) instead of absolute PL_norm in reward")]
    public bool useDeltaPlInReward = true;

    [Tooltip("Apply threshold bonus/penalty on delta PL_norm")]
    public bool usePlDeltaThresholdBonus = true;

    [Tooltip("If delta PL_norm >= this, add positive bonus")]
    public float plDeltaPositiveThreshold = 0.05f;

    [Tooltip("If delta PL_norm <= this, subtract penalty")]
    public float plDeltaNegativeThreshold = -0.05f;

    [Tooltip("Bonus added when delta PL_norm is sufficiently positive")]
    public float plDeltaPositiveBonus = 0.5f;

    [Tooltip("Penalty subtracted when delta PL_norm is sufficiently negative")]
    public float plDeltaNegativePenalty = 0.5f;

    [Tooltip("Final reward scale multiplier")]
    public float rewardScale = 5f;

    [Tooltip("Clamp final reward after scaling")]
    public bool useRewardClipping = true;

    [Tooltip("Minimum clipped reward")]
    public float rewardClipMin = -10f;

    [Tooltip("Maximum clipped reward")]
    public float rewardClipMax = 10f;

    private bool _hasPrevPlNormForReward = false;
    private float _prevPlNormForReward = 0f;

    // 최근에 계산된 글로벌 리워드 값
    private float _lastGlobalReward = 0f;

    // === 전역 throughput 카운터 ===
    private int _globalExitCount = 0;
    private int _exitCountAtObsStart = 0;

    // instant PL 계산용
    private int _prevGlobalExitCountInstant = 0;

    // instant QD/BT 변화량 스냅샷
    private int _prevTotalQDInstant = 0;
    private int _prevTotalBTInstant = 0;

    public void RegisterProductExit()
    {
        _globalExitCount++;
    }

    // ===== 관찰 윈도우 기반 리워드 =====
    [Header("RL Observation Window (per decision)")]
    [Tooltip("의사결정마다 T초 동안 PL/QD/FT/BT를 관찰해 윈도우 리워드를 계산할지 여부")]
    public bool useObservationWindow = false;

    [Tooltip("관찰 윈도우 길이 T (seconds)")]
    public float observationWindow = 8f;

    public enum ObservationTimeSource
    {
        ScaledTime,
        UnscaledTime,
        FixedTime
    }

    [Tooltip("관찰 윈도우 시간 기준 (ScaledTime 권장)")]
    public ObservationTimeSource observationTimeSource = ObservationTimeSource.ScaledTime;

    bool _isObserving = false;
    float _obsEndTime;

    // s_t 스냅샷
    private int _qdAtObsStart = 0;
    private int _btAtObsStart = 0;

    // 시간 평균 누적
    float _sumQD, _sumFT, _sumBT, _sumEC, _sumRO;
    int _sampleCount;

    // sink 터널 start throughput
    Dictionary<TunnelController, int> _sinkStartCounts = new Dictionary<TunnelController, int>();

    [System.Serializable]
    public class NodeData
    {
        public int nodeId;
        public string name;

        public bool isSpawner;
        public ProductSpawner spawner;
        public TunnelController tunnel;

        public TunnelController.TunnelState tunnelState;
        public int queueCount;
        public int queueCapacity;
    }

    public IReadOnlyDictionary<int, NodeData> Nodes => nodes;
    public IReadOnlyDictionary<int, List<int>> Adjacency => adjacency;

    [Header("Debug 옵션")]
    [Tooltip("Awake 시 한 번 그래프 구조를 로그로 출력")]
    public bool debugLogOnBuild = true;

    [Header("Compact State Debug (한 줄 요약 로그)")]
    [Tooltip("true면 일정 주기로 전체 노드 상태를 한 줄로 출력")]
    public bool debugCompactState = false;

    [Tooltip("Compact 상태 로그 주기(초)")]
    public float debugCompactInterval = 1f;

    private float _nextCompactLogTime = 0f;

    void Awake()
    {
        // Singleton 세팅
        if (Instance != null && Instance != this)
        {
            Debug.LogWarning("[FactoryEnvManager] 이미 인스턴스가 존재해서 두 번째 인스턴스를 제거합니다.");
            Destroy(this);
            return;
        }
        Instance = this;

        // 씬에서 자동 스캔
        if (spawners == null || spawners.Length == 0)
            spawners = FindObjectsOfType<ProductSpawner>();

        if (tunnels == null || tunnels.Length == 0)
            tunnels = FindObjectsOfType<TunnelController>();

        BuildNodeIndex();
        BuildGraphEdges();
        BuildGateImpact_Static();

        BuildAffectedTunnelSet_Static();
        if (debugLogOnBuild)
        {
            DumpGraphToLog();
        }

        _nextCompactLogTime = Time.time + debugCompactInterval;
        _nextGlobalRewardLogTime = Time.time + globalRewardLogInterval; // (유지) 필드 호환용
        ApplyTimeScale();
    }
    private void BuildGateImpact_Static()
    {
        _impactSizeByGate.Clear();
        _downstreamTunnelsByGate.Clear();

        foreach (var gid in _gateNodeIds)
        {
            if (!nodes.ContainsKey(gid)) continue;

            Queue<int> q = new Queue<int>();
            HashSet<int> visited = new HashSet<int>();
            visited.Add(gid);
            q.Enqueue(gid);

            while (q.Count > 0)
            {
                int cur = q.Dequeue();
                if (!adjacency.TryGetValue(cur, out var nexts) || nexts == null) continue;

                foreach (var nxt in nexts)
                {
                    if (!nodes.ContainsKey(nxt)) continue;
                    if (visited.Add(nxt)) q.Enqueue(nxt);
                }
            }

            // ✅ downstream 터널 집합 저장
            HashSet<int> downstreamTunnels = new HashSet<int>();
            foreach (var id in visited)
            {
                if (!nodes.TryGetValue(id, out var nd)) continue;
                if (!nd.isSpawner) downstreamTunnels.Add(id);
            }
            _downstreamTunnelsByGate[gid] = downstreamTunnels;

            // 영향도(터널 개수)도 유지
            _impactSizeByGate[gid] = downstreamTunnels.Count;
        }

        Debug.Log($"[GateImpact] built for {_impactSizeByGate.Count} gates. ({string.Join(",", _impactSizeByGate.Keys)})");
    }

    private int CountDownstreamBlockedNow(int gateId)
    {
        if (!_downstreamTunnelsByGate.TryGetValue(gateId, out var set) || set == null) return 0;
        if (tunnels == null) return 0;

        int c = 0;
        foreach (var t in tunnels)
        {
            if (t == null) continue;
            if (!set.Contains(t.nodeId)) continue;

            // ✅ 막힘 정의: 원하시는대로 고르세요
            if (t.IsFault || t.IsHold /*|| t.IsHalfHold*/) c++;
        }
        return c;
    }


    private void BuildAffectedTunnelSet_Static()
    {
        _affectedTunnels.Clear();

        // spawner nodeId들 시작점
        Queue<int> q = new Queue<int>();
        HashSet<int> visited = new HashSet<int>();

        if (spawners != null)
        {
            foreach (var sp in spawners)
            {
                if (sp == null) continue;
                int sid = sp.nodeId;
                if (sid < 0) continue;
                if (!nodes.ContainsKey(sid)) continue;

                if (visited.Add(sid))
                    q.Enqueue(sid);
            }
        }

        // 그래프 기반 BFS (상태/FAULT/HOLD 무시)
        while (q.Count > 0)
        {
            int cur = q.Dequeue();

            if (!adjacency.TryGetValue(cur, out var nexts) || nexts == null)
                continue;

            foreach (var nxt in nexts)
            {
                if (nxt < 0) continue;
                if (!nodes.ContainsKey(nxt)) continue;

                if (visited.Add(nxt))
                    q.Enqueue(nxt);
            }
        }

        // visited 중 터널만 affected로 등록
        foreach (var id in visited)
        {
            if (!nodes.TryGetValue(id, out var nd)) continue;
            if (!nd.isSpawner) _affectedTunnels.Add(id);
        }

        Debug.Log($"[Affected] static affected tunnels = {_affectedTunnels.Count}");
        // 필요하면 일부 출력
        // Debug.Log($"[Affected] ids sample: {string.Join(",", _affectedTunnels.Take(20))}");
    }
    void ApplyTimeScale()
    {
        Time.timeScale = simulationTimeScale;
        Time.fixedDeltaTime = 0.02f * Time.timeScale;

        Debug.Log($"[TimeScale] timeScale={Time.timeScale}, fixedDeltaTime={Time.fixedDeltaTime}");
    }

    void Update()
    {
        UpdateNodeStates();

        if (debugCompactState && Time.time >= _nextCompactLogTime)
        {
            DumpCompactStatesToLog();
            _nextCompactLogTime = Time.time + Mathf.Max(0.1f, debugCompactInterval);
        }

        if (useObservationWindow && _isObserving)
        {
            SampleForObservation();

            if (ObservationTimeNow() >= _obsEndTime)
            {
                FinishObservationAndComputeReward();
            }
        }
    }

    // ===================== 관찰 윈도우 API =====================

    public void BeginRewardObservation()
    {
        if (!useObservationWindow) return;

        // ✅ 이 관찰은 "시작 시점의 step"에 귀속된다 (겹쳐도 OK)
        // ✅ 관찰 시작 시점이 "어느 시나리오의 몇번째(localStep)"인지 티켓팅
        if (_scenarioAGlobalStep <= 0)
        {
            _scenarioAIndexTicketAtObsStart = -1;
            _scenarioALocalStepTicketAtObsStart = -1;
        }
        else
        {
            _scenarioAIndexTicketAtObsStart = ((_scenarioAGlobalStep - 1) / 3) + 1;
            _scenarioALocalStepTicketAtObsStart = ((_scenarioAGlobalStep - 1) % 3) + 1;
        }


        _isObserving = true;
        _obsEndTime = ObservationTimeNow() + observationWindow;

        _sumQD = _sumFT = _sumBT = _sumEC = _sumRO = 0f;
        _sampleCount = 0;
        _sinkStartCounts.Clear();

        _exitCountAtObsStart = _globalExitCount;

        int startQD = 0;
        int startBT = 0;

        if (tunnels != null)
        {
            foreach (var t in tunnels)
            {
                if (t == null) continue;


                if (t.queue != null)
                    startQD += t.queue.Count;

                if (t.IsHold || t.IsHalfHold)
                    startBT++;
            }
        }

        _qdAtObsStart = startQD;
        _btAtObsStart = startBT;

        if (tunnels != null)
        {
            foreach (var t in tunnels)
            {
                if (t == null) continue;
                if (t.isSink)
                    _sinkStartCounts[t] = t.totalExitedCount;
            }
        }
        _affectedAtObsStart = CountAffectedNow();
        _affectedBlockedAtObsStart = CountAffectedBlockedNow();
        // 게이트 BLOCKED 스냅샷 (관찰 시작)
        _gateDownstreamBlockedAtObsStart.Clear();
        _gateBlockedAtObsStart.Clear();

        foreach (var gid in _gateNodeIds)
        {
            _gateDownstreamBlockedAtObsStart[gid] = CountDownstreamBlockedNow(gid);
            _gateBlockedAtObsStart[gid] = IsGateBlocked(gid); // ✅ 추가: 관찰 시작 시점 gate blocked 여부 저장
        }




    }
    private int CountAffectedBlockedNow()
    {
        int c = 0;
        if (tunnels == null) return 0;

        foreach (var t in tunnels)
        {
            if (t == null) continue;
            if (!_affectedTunnels.Contains(t.nodeId)) continue;

            if (t.IsFault || t.IsHold || t.IsHalfHold) c++;
        }
        return c;
    }

    void SampleForObservation()
    {
        if (tunnels == null) return;

        int totalQD = 0;
        int faultCount = 0;
        int blockCount = 0;

        foreach (var t in tunnels)
        {
            if (t == null) continue;

            if (t.queue != null)
                totalQD += t.queue.Count;

            if (t.IsFault)
                faultCount++;

            if (t.IsHold || t.IsHalfHold)
                blockCount++;
        }

        _sumQD += totalQD;
        _sumFT += faultCount;
        _sumBT += blockCount;
        _sampleCount++;
    }
    private bool IsGateBlocked(int gateNodeId)
    {
        if (!nodes.TryGetValue(gateNodeId, out var nd)) return true;
        if (nd.isSpawner) return false; // 게이트가 스포너면 막힘 개념 없음(안전)

        var t = nd.tunnel;
        if (t == null) return true;

        // 막힘 정의
        if (t.State == TunnelController.TunnelState.FAULT) return true;
        if (t.State == TunnelController.TunnelState.HOLD) return true;

        return false; // RUN / HALF_HOLD
    }

    void FinishObservationAndComputeReward()
    {
        _isObserving = false;

        if (_sampleCount <= 0)
            return;

        float avgQD = _sumQD / _sampleCount;
        float avgFT = _sumFT / _sampleCount;
        float avgBT = _sumBT / _sampleCount;
        float ecT = 0f;
        float roT = 0f;

        int deltaExit = Mathf.Max(0, _globalExitCount - _exitCountAtObsStart);
        float plT = deltaExit;

        int endQD = 0;
        int endBT = 0;

        if (tunnels != null)
        {
            foreach (var t in tunnels)
            {
                if (t == null) continue;

                if (t.queue != null)
                    endQD += t.queue.Count;

                if (t.IsHold || t.IsHalfHold)
                    endBT++;
            }
        }

        float qdDeltaAbs = Mathf.Abs(endQD - _qdAtObsStart);
        //float btDeltaAbs = Mathf.Abs(endBT - _btAtObsStart);
        // ===================== Affected (Spawner reachability) =====================
        int endAffected = CountAffectedNow();

        int affectedBlockedEnd = CountAffectedBlockedNow();
        float affectedBlockedDeltaAbs = Mathf.Abs(affectedBlockedEnd - _affectedBlockedAtObsStart);

        _lastWindowAffectedAbs = affectedBlockedDeltaAbs;
        _lastWindowAffectedNorm = (maxAffected > 0f) ? Mathf.Clamp01(affectedBlockedDeltaAbs / maxAffected) : 0f;
        float btBase = Mathf.Abs(endBT - _btAtObsStart);
        float btExtra = 0f;

        int affectedReleased = Mathf.Max(0, _affectedAtObsStart - endAffected); // ✅ 풀린 것만

        if (useAffectedInReward)
        {
            btExtra = affectedToBtWeight * affectedReleased;
        }

        float btDeltaAbs = btBase + btExtra;

        if (debugLogWindowPl)
        {
            Debug.Log($"[AffectedReach] startUnreachable={_affectedAtObsStart} endUnreachable={endAffected} released={affectedReleased} " +
                      $"| BT(base)={btBase:F0} + BT(extra_affectedReleased)={btExtra:F0} => dBT={btDeltaAbs:F0}");
        }


        if (debugLogWindowPl)
        {
            Debug.Log($"  [AffectedPath] blocked start={_affectedBlockedAtObsStart} end={affectedBlockedEnd} d=|Δ|={affectedBlockedDeltaAbs:F0}  (added to BT)");
        }

        if (debugLogWindowPl)
        {
            Debug.Log($"  [Affected] useAffectedInReward={useAffectedInReward} affectedTunnelCount={_affectedTunnels.Count}");
        }


        // ✅ Scenario A: SR(T) 계산 (E-q 또는 K-p, 음수면 0)
        int holdDelta = CaptureScenarioAHoldAtObservationEndAndLog(); // >=0
        float srT = (float)holdDelta; // ✅ 스케일/정규화/제한 없음. 원값 그대로


        float plN, qdN, btN, srN, ecN, roN;
        float r = ComputeGlobalRewardFromValues(
            plT, qdDeltaAbs, btDeltaAbs, srT, ecT, roT,
            out plN, out qdN, out btN, out srN, out ecN, out roN
        );
        // ===== Spawner Release Reward (event-based) =====
        // ===== Gate Release Reward (event-based) =====
        if (useGateReleaseReward && _gateBlockedAtObsStart.Count > 0)
        {
            float releaseImpactSum = 0f;
            int releasedCount = 0;

            foreach (var gid in _gateNodeIds)
            {
                bool wasBlocked = false;
                if (!_gateBlockedAtObsStart.TryGetValue(gid, out wasBlocked)) continue;

                bool isBlockedNow = IsGateBlocked(gid);

                // BLOCKED였다가 PASSABLE로 풀렸을 때만 보상
                if (wasBlocked && !isBlockedNow)
                {
                    releasedCount++;
                    int impact = 0;
                    if (_impactSizeByGate.TryGetValue(gid, out impact))
                        releaseImpactSum += impact;
                }
            }

            // step 가중치
            float stepW = 1f;
            int localStep = _scenarioALocalStepTicketAtObsStart;
            if (localStep == 1) stepW = stepWeight1;
            else if (localStep == 2) stepW = stepWeight2;
            else if (localStep == 3) stepW = stepWeight3;

            releaseImpactSum *= stepW;

            float releaseImpactNorm = (maxGateImpact > 0f)
                ? Mathf.Clamp01(releaseImpactSum / maxGateImpact)
                : 0f;

            _lastWindowGateReleaseAbs = releaseImpactSum;
            _lastWindowGateReleaseNorm = releaseImpactNorm;

            r += wGateRelease * releaseImpactNorm;

            if (debugLogWindowPl)
            {
                Debug.Log($"  [GateRelease] released={releasedCount}, impactSum={releaseImpactSum:F1}, " +
                          $"norm={releaseImpactNorm:F3}, stepW={stepW:F2} (added to R)");
            }
        }


        // ===================== Scenario Reward Decay 적용 =====================
        float decayFactor = 1f;

        if (useScenarioRewardDecay && _activeScenarioIndexForDecay > 0)
        {
            float elapsed = Mathf.Max(0f, ScenarioTimeNow() - _activeScenarioStartTime);
            decayFactor = Mathf.Exp(-scenarioRewardDecayK * elapsed);
            decayFactor = Mathf.Max(minScenarioRewardFactor, decayFactor);

            r *= decayFactor;

            if (debugScenarioRewardDecay)
            {
                Debug.Log($"[ScenarioDecay] scenario={_activeScenarioIndexForDecay} elapsed={elapsed:F2}s " +
                        $"k={scenarioRewardDecayK:F3} factor={decayFactor:F3} => R(after)={r:F3}");
            }
        }


        _lastGlobalReward = r;
        _lastWindowPlT = plT;
        _lastWindowPlNorm = plN;// ✅ window metric 저장 (DqnAgent에서 msg로 전송할 값)
        _lastWindowQdAbs = qdDeltaAbs;
        _lastWindowBtAbs = btDeltaAbs;
        _lastWindowSrT = srT;

        _lastWindowQdNorm = qdN;
        _lastWindowBtNorm = btN;
        _lastWindowSrNorm = srN;

        if (debugLogWindowPl)
        {
            Debug.Log(
                $"[FactoryReward(window-metrics)] T={observationWindow:F1}s\n" +
                $"  PL: exitCount {_exitCountAtObsStart} -> {_globalExitCount} => PL(T)={plT:F0}\n" +
                $"  QD: totalQ {_qdAtObsStart} -> {endQD} => dQD=|Δ|={qdDeltaAbs:F0}\n" +
                $"  BT: blocked {_btAtObsStart} -> {endBT} => dBT=|Δ|={btDeltaAbs:F0}\n" +
                $"  SR: holdDelta={holdDelta} => SR(T)={srT:F0}\n" +
                $"  (avg for reference) QD_avg={avgQD:F2}, BT_avg={avgBT:F2}"
            );
        }

        if (debugLogGlobalReward)
        {
            Debug.Log(
                $"[FactoryReward(window)] R={r:F3} | " +
                $"PL(T)={plT:F2}, dQD={qdDeltaAbs:F2}, dBT={btDeltaAbs:F2}, SR(T)={srT:F2} | " +
                $"PL~={plN:F2}, dQD~={qdN:F2}, dBT~={btN:F2}, SR~={srN:F2}"
            );
        }
        // ===== 시나리오 끝(localStep==3)에서 PL rate 요약 생성 =====
        if (useScenarioPlRate)
        {
            int scenarioIndex = _scenarioAIndexTicketAtObsStart;
            int localStep = _scenarioALocalStepTicketAtObsStart;

            if (scenarioIndex > 0 && scenarioIndex == _activeScenarioIndex && localStep == 3)
            {
                int exitEnd = _globalExitCount;
                float elapsed = Mathf.Max(0.001f, NowTime() - _scenarioTimeAtStart);

                int deltaExitScenario = Mathf.Max(0, exitEnd - _scenarioExitAtStart);
                float plRate = deltaExitScenario / elapsed;  // ✅ 시간당 처리율

                _lastScenarioIndex = scenarioIndex;
                _lastScenarioElapsed = elapsed;
                _lastScenarioDeltaExit = deltaExitScenario;
                _lastScenarioPlRate = plRate;
                _hasScenarioSummary = true;
            }
        }



    }

    // ===================== 노드 인덱스 =====================

    void BuildNodeIndex()
    {
        nodes.Clear();
        _lastTunnelStates.Clear();
        faultRewards.Clear();

        if (spawners != null)
        {
            foreach (var sp in spawners)
            {
                if (sp == null) continue;

                int id = sp.nodeId;
                if (id < 0)
                {
                    Debug.LogWarning($"[FactoryEnvManager] Spawner '{sp.name}' 의 nodeId가 설정되지 않음 (<0). 그래프에서 제외.");
                    continue;
                }

                if (nodes.ContainsKey(id))
                {
                    Debug.LogWarning($"[FactoryEnvManager] nodeId={id} 중복! (Spawner '{sp.name}')");
                    continue;
                }

                NodeData data = new NodeData
                {
                    nodeId = id,
                    name = sp.name,
                    isSpawner = true,
                    spawner = sp,
                    tunnel = null,
                    tunnelState = TunnelController.TunnelState.RUN,
                    queueCount = 0,
                    queueCapacity = 0
                };

                nodes.Add(id, data);
            }
        }

        if (tunnels != null)
        {
            foreach (var t in tunnels)
            {
                if (t == null) continue;

                int id = t.nodeId;
                if (id < 0)
                {
                    Debug.LogWarning($"[FactoryEnvManager] Tunnel '{t.name}' 의 nodeId가 설정되지 않음 (<0). 그래프에서 제외.");
                    continue;
                }

                if (nodes.ContainsKey(id))
                {
                    Debug.LogWarning($"[FactoryEnvManager] nodeId={id} 중복! (Tunnel '{t.name}')");
                    continue;
                }

                int qCount = 0;
                int qCap = 0;

                if (t.queue != null)
                {
                    qCount = t.queue.Count;
                    qCap = t.queue.Capacity;
                }

                NodeData data = new NodeData
                {
                    nodeId = id,
                    name = t.name,
                    isSpawner = false,
                    spawner = null,
                    tunnel = t,
                    tunnelState = t.State,
                    queueCount = qCount,
                    queueCapacity = qCap
                };

                nodes.Add(id, data);
                _lastTunnelStates[t] = t.State;
            }
        }
    }

    // ===================== 그래프 간선 빌드 =====================

    void BuildGraphEdges()
    {
        adjacency.Clear();

        if (spawners != null)
        {
            foreach (var sp in spawners)
            {
                if (sp == null) continue;
                int fromId = sp.nodeId;
                if (fromId < 0) continue;
                if (!nodes.ContainsKey(fromId)) continue;

                if (!adjacency.TryGetValue(fromId, out var list))
                {
                    list = new List<int>();
                    adjacency.Add(fromId, list);
                }

                if (sp.firstTunnels != null)
                {
                    foreach (var t in sp.firstTunnels)
                    {
                        if (t == null) continue;
                        int toId = t.nodeId;
                        if (toId < 0) continue;
                        if (!nodes.ContainsKey(toId)) continue;

                        if (!list.Contains(toId))
                            list.Add(toId);
                    }
                }
            }
        }

        if (tunnels != null)
        {
            foreach (var t in tunnels)
            {
                if (t == null) continue;
                int fromId = t.nodeId;
                if (fromId < 0) continue;
                if (!nodes.ContainsKey(fromId)) continue;

                if (!adjacency.TryGetValue(fromId, out var list))
                {
                    list = new List<int>();
                    adjacency.Add(fromId, list);
                }

                var next = t.nextTunnelsForGraph;
                if (next == null) continue;

                foreach (var child in next)
                {
                    if (child == null) continue;
                    int toId = child.nodeId;
                    if (toId < 0) continue;
                    if (!nodes.ContainsKey(toId)) continue;

                    if (!list.Contains(toId))
                        list.Add(toId);
                }
            }
        }
    }

    // ===================== 상태 갱신 + 고장 리워드 이벤트 =====================

    void UpdateNodeStates()
    {
        if (tunnels == null) return;

        foreach (var t in tunnels)
        {
            if (t == null) continue;
            int id = t.nodeId;
            if (id < 0) continue;
            if (!nodes.TryGetValue(id, out var data)) continue;

            if (!data.isSpawner)
            {
                var currentState = t.State;

                if (_lastTunnelStates.TryGetValue(t, out var prevState))
                {
                    if (prevState != TunnelController.TunnelState.FAULT &&
                        currentState == TunnelController.TunnelState.FAULT)
                    {
                        OnTunnelFailed(t);
                    }
                    else if (prevState == TunnelController.TunnelState.FAULT &&
                             currentState != TunnelController.TunnelState.FAULT)
                    {
                        OnTunnelRepaired(t);
                    }
                }

                _lastTunnelStates[t] = currentState;

                data.tunnelState = currentState;

                if (t.queue != null)
                {
                    data.queueCount = t.queue.Count;
                    data.queueCapacity = t.queue.Capacity;
                }
                else
                {
                    data.queueCount = 0;
                    data.queueCapacity = 0;
                }
            }
        }
    }

    void OnTunnelFailed(TunnelController t)
    {
        float reward = Random.Range(minFaultReward, maxFaultReward);
        faultRewards[t] = reward;
    }

    void OnTunnelRepaired(TunnelController t)
    {
        if (faultRewards.ContainsKey(t))
        {
            faultRewards.Remove(t);
        }
    }

    public TunnelController GetBestFaultyTunnel()
    {
        TunnelController best = null;
        float bestReward = float.NegativeInfinity;

        foreach (var kvp in faultRewards)
        {
            if (kvp.Value > bestReward)
            {
                bestReward = kvp.Value;
                best = kvp.Key;
            }
        }

        return best;
    }

    // ----- 글로벌 리워드 계산 -----

    void ComputeRawMetrics(out float PL, out float QD, out float BT, out float EC, out float RO)
    {
        PL = 0f;
        QD = 0f;
        BT = 0f;
        EC = 0f;
        RO = 0f;

        int currentQD = 0;
        int currentBT = 0;

        foreach (var kv in nodes)
        {
            var n = kv.Value;
            if (n.isSpawner) continue;

            currentQD += n.queueCount;

            switch (n.tunnelState)
            {
                case TunnelController.TunnelState.HOLD:
                case TunnelController.TunnelState.HALF_HOLD:
                    currentBT += 1;
                    break;
            }
        }

        QD = Mathf.Abs(currentQD - _prevTotalQDInstant);
        BT = Mathf.Abs(currentBT - _prevTotalBTInstant);
        _prevTotalQDInstant = currentQD;
        _prevTotalBTInstant = currentBT;

        int deltaExit = _globalExitCount - _prevGlobalExitCountInstant;
        if (deltaExit > 0) PL = deltaExit;
        else PL = 0f;

        _prevGlobalExitCountInstant = _globalExitCount;
    }

    public float ComputeGlobalRewardFromValues(
        float PL, float QD, float BT, float SR, float EC, float RO,
        out float PL_norm, out float QD_norm, out float BT_norm, out float SR_norm, out float EC_norm, out float RO_norm)
    {
        PL_norm = (maxPL > 0f) ? Mathf.Clamp01(PL / maxPL) : 0f;
        QD_norm = (maxQD > 0f) ? Mathf.Clamp01(QD / maxQD) : 0f;
        BT_norm = (maxBT > 0f) ? Mathf.Clamp01(BT / maxBT) : 0f;

        // SR is already prepared by caller (0~1 or compatible scale)
        SR_norm = SR;

        EC_norm = (maxEC > 0f) ? Mathf.Clamp01(EC / maxEC) : 0f;
        RO_norm = (maxRO > 0f) ? Mathf.Clamp01(RO / maxRO) : 0f;

        float plTerm = PL_norm;
        if (useDeltaPlInReward)
        {
            plTerm = _hasPrevPlNormForReward ? (PL_norm - _prevPlNormForReward) : 0f;
        }

        _prevPlNormForReward = PL_norm;
        _hasPrevPlNormForReward = true;

        float reward =
            +w1_PL * plTerm
            + w2_QD * QD_norm
            + w4_BT * BT_norm
            + w7_SR * SR_norm
            - w5_EC * EC_norm
            - w6_RO * RO_norm;

        if (usePlDeltaThresholdBonus)
        {
            if (plTerm >= plDeltaPositiveThreshold)
                reward += plDeltaPositiveBonus;
            else if (plTerm <= plDeltaNegativeThreshold)
                reward -= plDeltaNegativePenalty;
        }

        reward *= rewardScale;

        if (useRewardClipping)
            reward = Mathf.Clamp(reward, rewardClipMin, rewardClipMax);

        return reward;
    }


    public float ComputeGlobalReward(
        out float PL, out float QD, out float BT, out float SR, out float EC, out float RO,
        out float PL_norm, out float QD_norm, out float BT_norm, out float SR_norm, out float EC_norm, out float RO_norm)
    {
        ComputeRawMetrics(out PL, out QD, out BT, out EC, out RO);

        SR = 0f; // 즉시형 스냅샷에서는 SR 의미 없으니 0

        return ComputeGlobalRewardFromValues(
            PL, QD, BT, SR, EC, RO,
            out PL_norm, out QD_norm, out BT_norm, out SR_norm, out EC_norm, out RO_norm
        );
    }


    public float GetLastGlobalReward() => _lastGlobalReward;
    public int GetTotalProductionPl() => _globalExitCount;
    public float GetLastWindowPl() => _lastWindowPlT;
    public float GetLastWindowPlNorm() => _lastWindowPlNorm;
    public float GetLastWindowQdAbs() => _lastWindowQdAbs;
    public float GetLastWindowBtAbs() => _lastWindowBtAbs;
    public float GetLastWindowSrT() => _lastWindowSrT;

    public float GetLastWindowQdNorm() => _lastWindowQdNorm;
    public float GetLastWindowBtNorm() => _lastWindowBtNorm;
    public float GetLastWindowSrNorm() => _lastWindowSrNorm;


    // ===================== Debug 출력 =====================

    void DumpGraphToLog()
    {
        Debug.Log("===== FactoryEnvManager Graph Dump =====");

        foreach (var pair in adjacency)
        {
            int from = pair.Key;
            string fromName = nodes.TryGetValue(from, out var n) ? n.name : "Unknown";

            var list = pair.Value;
            string targets = "";

            for (int i = 0; i < list.Count; i++)
            {
                int to = list[i];
                string toName = nodes.TryGetValue(to, out var nn) ? nn.name : "Unknown";
                targets += $"{to}({toName})";
                if (i < list.Count - 1) targets += ", ";
            }

            Debug.Log($"{from}({fromName}) -> [{targets}]");
        }
    }

    void DumpCompactStatesToLog()
    {
        if (nodes.Count == 0) return;

        List<int> ids = new List<int>(nodes.Keys);
        ids.Sort();

        StringBuilder sb = new StringBuilder();
        sb.Append("[FactoryCompact] ");

        for (int i = 0; i < ids.Count; i++)
        {
            int id = ids[i];
            if (!nodes.TryGetValue(id, out var n)) continue;

            if (n.isSpawner)
            {
                sb.AppendFormat("{0}({1}):0", n.nodeId, n.name);
            }
            else
            {
                int stateCode = StateToInt(n.tunnelState);
                sb.AppendFormat("{0}({1}):{2} Q={3}/{4}",
                    n.nodeId, n.name, stateCode, n.queueCount, n.queueCapacity);
            }

            if (i < ids.Count - 1)
                sb.Append(" | ");
        }

        Debug.Log(sb.ToString());
    }

    int StateToInt(TunnelController.TunnelState s)
    {
        switch (s)
        {
            case TunnelController.TunnelState.RUN: return 0;
            case TunnelController.TunnelState.HALF_HOLD: return 1;
            case TunnelController.TunnelState.HOLD: return 2;
            case TunnelController.TunnelState.FAULT: return 3;
        }
        return -1;
    }

    // ===================== 외부에서 쓸 수 있는 헬퍼 =====================

    public NodeData GetNode(int nodeId)
    {
        nodes.TryGetValue(nodeId, out var n);
        return n;
    }

    public List<int> GetNeighbors(int nodeId)
    {
        if (adjacency.TryGetValue(nodeId, out var list))
            return list;

        return new List<int>();
    }
}
