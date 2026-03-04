using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using UnityEngine;
using Debug = UnityEngine.Debug;

/// <summary>
/// DQN bridge for Unity:
/// - builds state vectors
/// - exchanges actions/transitions with Python
/// - records rewards per step
/// </summary>
public class DqnAgent : MonoBehaviour
{
    [Header("Environment References")]
    public FactoryEnvManager factoryEnv;
    public RepairTaskManager repairTaskManager;

    [Header("Network / TCP (optional)")]
    [Tooltip("TCP client for Python DQN server (optional)")]
    public DqnTcpClient tcpClient;
    [Tooltip("If true, send transition JSON over TCP")]
    public bool sendTransitionOverTcp = false;

    [Header("Debug Options")]
    public bool debugLogs = true;
    [Tooltip("Log decision-related messages")]
    public bool logDecision = true;
    [Tooltip("Log reward-related messages")]
    public bool logReward = true;
    [Tooltip("Verbose logs: state, node snapshot, JSON preview")]
    public bool logVerboseDebug = false;

    [Tooltip("Log state vector values")]
    public bool logStateVector = true;

    [Tooltip("Max number of state elements to print")]
    public int maxStateElementsToLog = 32;

    [Tooltip("Print stack trace on duplicate RecordAction")]
    public bool logStackTraceOnDuplicateRecord = true;

    [Header("State: distance feature")]
    [Tooltip("Include robot-to-node distance feature")]
    public bool includeRobotDistance = true;

    [Tooltip("Distance normalization scale (dist/scale)")]
    public float distanceNormScale = 50f;
    [Tooltip("Per-node PL normalization max (delta per decision)")]
    public float perNodePlMax = 50f;
    [Tooltip("Normalize queue-related features to reduce state-scale imbalance")]
    public bool normalizeQueueFeatures = true;
    [Tooltip("Normalization max for queue capacity feature")]
    public float queueCapacityNormMax = 20f;
    // Per-node cached values (decision-step based)
    List<int> cachedTunnelNodeIds = null;
    int[] lastTotalDispatchedByNode = null;
    float[] prevPlByNode = null;
    float[] prevQdByNode = null;

    // ===== Transition 버퍼 =====
    float[] lastState;
    int lastActionId = -1;
    int lastNodeId = -1;
    bool hasPendingTransition = false;

    int transitionStepCounter = 0;

    bool waitingActionReply = false;
    bool hasLastActionReply = false;
    int lastChosenNodeId = -1;
    int[] lastCandidateNodeIds = null;
    float[] lastQValues = null;
    float lastEpsilon = 0f;
    bool lastIsRandom = false;

    [Serializable]
    public class TransitionMessage
    {
        public string type = "transition";
        public int action_id;
        public int node_id;
        public float reward;
        public float[] state_t;
        public float[] state_tp1;
        public int[] next_candidate_node_ids;
        public float pl_t;
        public float qd_t;
        public float bt_t;
        public float sr_t;
        public float pl_total;
        public float pl_n;
        public float qd_n;
        public float bt_n;
        public float sr_n;
    }

    /// <summary>
    /// </summary>
    [Serializable]
    public class ActionRequestMessage
    {
        public string type = "action_request";
        public float[] state;
        public int[] candidate_node_ids;
        public float epsilon;
    }

    void Awake()
    {
        if (factoryEnv == null)
        {
            factoryEnv = FactoryEnvManager.Instance;
        }

        if (tcpClient != null)
        {
            tcpClient.OnActionReply += HandleActionReplyFromPython;
        }
    }

    void OnDestroy()
    {
        if (tcpClient != null)
        {
            tcpClient.OnActionReply -= HandleActionReplyFromPython;
        }
    }

    // =========================
    // =========================

    /// <summary>
    /// </summary>
    public void RecordAction(int actionId, int nodeId)
    {
        if (factoryEnv == null)
        {
            Debug.LogError("[DqnAgent] FactoryEnvManager reference is missing.");
            return;
        }

        if (hasPendingTransition)
        {
            Debug.LogWarning(
                $"[DqnAgent] RecordAction called before previous transition finished " +
                $"(prevActionId={lastActionId}, prevNodeId={lastNodeId} ??newActionId={actionId}, newNodeId={nodeId})"
            );

            if (logStackTraceOnDuplicateRecord)
            {
                var st = new StackTrace(true);
                Debug.Log($"[DqnAgent] Duplicate RecordAction stack trace:{st}");
            }
        }

        lastState = BuildStateVector(); // s_t
        lastActionId = actionId;
        lastNodeId = nodeId;
        hasPendingTransition = true;

        if (debugLogs && logDecision)
        {
            Debug.Log($"[DqnAgent] RecordAction: actionId={actionId}, nodeId={nodeId}, state_dim={lastState?.Length ?? 0}");
            if (logVerboseDebug && logStateVector)
            {
                DebugLogState("s_t", lastState);
            }
        }
    }


    /// <summary>
    /// </summary>
    public void FinishStepAndSend()
    {
        if (!hasPendingTransition)
            return;

        if (factoryEnv == null)
        {
            Debug.LogError("[DqnAgent] FactoryEnvManager reference is missing.");
            return;
        }

        int actionId = lastActionId;
        int nodeId = lastNodeId;
        float[] state_t = lastState;

        hasPendingTransition = false;

        if (factoryEnv.useObservationWindow)
        {
            factoryEnv.BeginRewardObservation();
            if (debugLogs)
            {
                Debug.Log(
                    $"[DqnAgent] BeginRewardObservation() - window T={factoryEnv.observationWindow:F2}s " +
                    $"(actionId={actionId}, nodeId={nodeId})"
                );
            }
        }

        StartCoroutine(CoWaitWindowAndSend(actionId, nodeId, state_t));
    }


    /// <summary>
    /// </summary>
    IEnumerator CoWaitWindowAndSend(int actionId, int nodeId, float[] state_t)
    {
        float waitT = 0f;

        if (factoryEnv.useObservationWindow)
        {
            waitT = Mathf.Max(0f, factoryEnv.observationWindow);
        }

        if (waitT > 0f)
        {
            float endTime = factoryEnv.GetObservationTimeNow() + waitT;
            while (factoryEnv.GetObservationTimeNow() < endTime)
            {
                yield return null;
            }
        }
        else
        {
            yield return null;
        }

        float reward;
        float plT = 0f, qdT = 0f, btT = 0f, srT = 0f;
        float plTotal = 0f;
        float plN = 0f, qdN = 0f, btN = 0f, srN = 0f;
        if (factoryEnv.useObservationWindow)
        {
            reward = factoryEnv.GetLastGlobalReward();
            plT = factoryEnv.GetLastWindowPl();
            qdT = factoryEnv.GetLastWindowQdAbs();
            btT = factoryEnv.GetLastWindowBtAbs();
            srT = factoryEnv.GetLastWindowSrT();
            plN = factoryEnv.GetLastWindowPlNorm();
            qdN = factoryEnv.GetLastWindowQdNorm();
            btN = factoryEnv.GetLastWindowBtNorm();
            srN = factoryEnv.GetLastWindowSrNorm();
        }
        else
        {
            reward = GetInstantReward(out plT, out qdT, out btT, out srT, out plN, out qdN, out btN, out srN);
        }
        plTotal = factoryEnv.GetTotalProductionPl();

        float[] nextState = BuildStateVector();
        int[] nextCandidateNodeIds = GetNextCandidateNodeIds();

        UpdatePrevStepValues();

        transitionStepCounter++;

        var msg = new TransitionMessage
        {
            action_id = actionId,
            node_id = nodeId,
            reward = reward,
            state_t = state_t,
            state_tp1 = nextState,
            next_candidate_node_ids = nextCandidateNodeIds,
            pl_t = plT,
            qd_t = qdT,
            bt_t = btT,
            sr_t = srT,
            pl_total = plTotal,
            pl_n = plN,
            qd_n = qdN,
            bt_n = btN,
            sr_n = srN
        };

        string json = JsonUtility.ToJson(msg);

        if (debugLogs && logDecision)
        {
            Debug.Log(
                $"[DqnAgent] FinishStepAndSend(step={transitionStepCounter}) " +
                $"actionId={actionId}, nodeId={nodeId}, reward={reward:F3}"
            );
            if (logVerboseDebug) Debug.Log(
                $"[DqnAgent] state_t_dim={state_t?.Length ?? 0}, " +
                $"state_tp1_dim={nextState?.Length ?? 0}"
            );

            if (logVerboseDebug && logStateVector)
            {
                DebugLogState("s_t", state_t);
                DebugLogState("s_tp1", nextState);
            }

            if (logVerboseDebug) DebugLogNodeSnapshot();

            if (logVerboseDebug) Debug.Log("[DqnAgent] Transition JSON (preview): " + json);
        }

        if (sendTransitionOverTcp && tcpClient != null)
        {
            try
            {
                tcpClient.SendJsonLine(json);
            }
            catch (Exception e)
            {
                Debug.LogError($"[DqnAgent] TCP send exception: {e}");
            }
        }
    }


    // =========================
    // =========================

    /// <summary>
    /// </summary>
    void HandleActionReplyFromPython(
        int chosenNodeId,
        int[] candidateNodeIds,
        float[] qValues,
        float epsilon,
        bool isRandom
    )
    {
        if (!waitingActionReply)
        {
            if (debugLogs)
            {
                Debug.Log($"[DqnAgent] (late) action_reply: chosen={chosenNodeId}, eps={epsilon}, random={isRandom}");
            }
            return;
        }

        lastChosenNodeId = chosenNodeId;
        lastCandidateNodeIds = candidateNodeIds;
        lastQValues = qValues;
        lastEpsilon = epsilon;
        lastIsRandom = isRandom;

        hasLastActionReply = true;
        waitingActionReply = false;

        if (debugLogs && logDecision)
        {
            Debug.Log($"[DqnAgent] action_reply received: chosen={chosenNodeId}, eps={epsilon}, random={isRandom}");
        }
    }

    /// <summary>
    ///
    /// - onDone: (chosenNodeId, isRandomFromEps) 콜백
    /// </summary>
    public IEnumerator CoRequestActionAndPickNode(
        List<int> candidates,
        float epsilon,
        Action<int, bool> onDone
    )
    {
        if (tcpClient == null)
        {
            int fallbackNodeId = (candidates != null && candidates.Count > 0)
                ? candidates[UnityEngine.Random.Range(0, candidates.Count)]
                : -1;

            if (debugLogs)
            {
                Debug.Log($"[DqnAgent] TCP unavailable -> fallback action nodeId={fallbackNodeId}");
            }

            onDone?.Invoke(fallbackNodeId, true);
            yield break;
        }

        if (candidates == null || candidates.Count == 0)
        {
            if (debugLogs)
                Debug.LogWarning("[DqnAgent] CoRequestActionAndPickNode: no candidates");
            onDone?.Invoke(-1, true);
            yield break;
        }

        float[] stateVec = BuildStateVector();

        ActionRequestMessage req = new ActionRequestMessage
        {
            state = stateVec,
            candidate_node_ids = candidates.ToArray(),
            epsilon = epsilon
        };

        string json = JsonUtility.ToJson(req);

        if (debugLogs && logDecision)
        {
            Debug.Log($"[DqnAgent] action_request sent: candidates=[{string.Join(",", candidates)}], eps={epsilon:F3}");
        }

        waitingActionReply = true;
        hasLastActionReply = false;

        tcpClient.SendJsonLine(json);

        float timeout = 2.0f;
        float startTime = Time.time;

        while (waitingActionReply && (Time.time - startTime) < timeout)
        {
            yield return null;
        }

        if (!hasLastActionReply)
        {
            int fallbackNodeId = candidates[UnityEngine.Random.Range(0, candidates.Count)];
            if (debugLogs)
            {
                Debug.LogWarning($"[DqnAgent] action_reply timeout -> fallback nodeId={fallbackNodeId}");
            }
            onDone?.Invoke(fallbackNodeId, true);
            yield break;
        }

        int chosen = lastChosenNodeId;
        bool isRandom = lastIsRandom;

        if (debugLogs && logDecision)
        {
            Debug.Log($"[DqnAgent] final choice nodeId={chosen}, epsRandom={isRandom}");
        }

        onDone?.Invoke(chosen, isRandom);
    }

    // =========================
    // =========================

    /// <summary>
    ///
    ///       [ stateIndex, queueCount, queueCapacity, supplyCount ]
    /// </summary>

    void EnsureNodeCache()
    {
        if (factoryEnv == null || factoryEnv.Nodes == null)
            return;

        var nodesDict = factoryEnv.Nodes;
        int tunnelCount = 0;
        foreach (var kv in nodesDict)
        {
            if (!kv.Value.isSpawner)
                tunnelCount++;
        }

        if (cachedTunnelNodeIds != null && cachedTunnelNodeIds.Count == tunnelCount)
            return;

        cachedTunnelNodeIds = new List<int>(tunnelCount);
        foreach (var kv in nodesDict)
        {
            if (!kv.Value.isSpawner)
                cachedTunnelNodeIds.Add(kv.Key);
        }

        cachedTunnelNodeIds.Sort();

        lastTotalDispatchedByNode = new int[tunnelCount];
        prevPlByNode = new float[tunnelCount];
        prevQdByNode = new float[tunnelCount];

        for (int i = 0; i < tunnelCount; i++)
        {
            int nodeId = cachedTunnelNodeIds[i];
            if (nodesDict.TryGetValue(nodeId, out var data) && data.tunnel != null)
                lastTotalDispatchedByNode[i] = data.tunnel.totalDispatchedCount;
            else
                lastTotalDispatchedByNode[i] = 0;
        }
    }

    void ComputeCurrentPerNodeValues(out float[] plCur, out float[] qdCur)
    {
        plCur = Array.Empty<float>();
        qdCur = Array.Empty<float>();

        if (factoryEnv == null || factoryEnv.Nodes == null)
            return;

        EnsureNodeCache();
        if (cachedTunnelNodeIds == null || cachedTunnelNodeIds.Count == 0)
            return;

        var nodesDict = factoryEnv.Nodes;
        int n = cachedTunnelNodeIds.Count;
        plCur = new float[n];
        qdCur = new float[n];

        for (int i = 0; i < n; i++)
        {
            int nodeId = cachedTunnelNodeIds[i];
            if (!nodesDict.TryGetValue(nodeId, out var data))
                continue;

            int total = (data.tunnel != null) ? data.tunnel.totalDispatchedCount : 0;
            int prevTotal = (lastTotalDispatchedByNode != null && i < lastTotalDispatchedByNode.Length)
                ? lastTotalDispatchedByNode[i]
                : 0;

            int delta = total - prevTotal;
            if (delta < 0) delta = 0;

            plCur[i] = (perNodePlMax > 0f) ? Mathf.Clamp01(delta / perNodePlMax) : 0f;

            if (normalizeQueueFeatures)
            {
                float cap = Mathf.Max(1f, data.queueCapacity);
                qdCur[i] = Mathf.Clamp01(data.queueCount / cap);
            }
            else
            {
                qdCur[i] = data.queueCount;
            }
        }
    }

    void UpdatePrevStepValues()
    {
        if (factoryEnv == null || factoryEnv.Nodes == null)
            return;

        EnsureNodeCache();
        if (cachedTunnelNodeIds == null || cachedTunnelNodeIds.Count == 0)
            return;

        var nodesDict = factoryEnv.Nodes;
        int n = cachedTunnelNodeIds.Count;

        for (int i = 0; i < n; i++)
        {
            int nodeId = cachedTunnelNodeIds[i];
            if (!nodesDict.TryGetValue(nodeId, out var data))
                continue;

            int total = (data.tunnel != null) ? data.tunnel.totalDispatchedCount : 0;
            int prevTotal = (lastTotalDispatchedByNode != null && i < lastTotalDispatchedByNode.Length)
                ? lastTotalDispatchedByNode[i]
                : 0;

            int delta = total - prevTotal;
            if (delta < 0) delta = 0;

            if (prevPlByNode != null && i < prevPlByNode.Length)
                prevPlByNode[i] = (perNodePlMax > 0f) ? Mathf.Clamp01(delta / perNodePlMax) : 0f;
            if (prevQdByNode != null && i < prevQdByNode.Length)
            {
                if (normalizeQueueFeatures)
                {
                    float cap = Mathf.Max(1f, data.queueCapacity);
                    prevQdByNode[i] = Mathf.Clamp01(data.queueCount / cap);
                }
                else
                {
                    prevQdByNode[i] = data.queueCount;
                }
            }
            if (lastTotalDispatchedByNode != null && i < lastTotalDispatchedByNode.Length)
                lastTotalDispatchedByNode[i] = total;
        }
    }

    float[] BuildStateVector()
    {
        if (factoryEnv == null || factoryEnv.Nodes == null)
            return Array.Empty<float>();

        EnsureNodeCache();
        if (cachedTunnelNodeIds == null || cachedTunnelNodeIds.Count == 0)
            return Array.Empty<float>();

        var nodesDict = factoryEnv.Nodes;
        ComputeCurrentPerNodeValues(out float[] plCur, out float[] qdCur);

        Vector3 robotPos = Vector3.zero;
        bool hasRobot = false;
        if (repairTaskManager != null && repairTaskManager.robot != null)
        {
            hasRobot = true;
            robotPos = repairTaskManager.robot.transform.position;
        }

        int n = cachedTunnelNodeIds.Count;
        int perNodeFeatureCount = includeRobotDistance ? 8 : 7;
        List<float> features = new List<float>(n * perNodeFeatureCount);

        for (int i = 0; i < n; i++)
        {
            int nodeId = cachedTunnelNodeIds[i];
            if (!nodesDict.TryGetValue(nodeId, out var data))
                continue;

            float plPrev = (prevPlByNode != null && i < prevPlByNode.Length) ? prevPlByNode[i] : 0f;
            float qdPrev = (prevQdByNode != null && i < prevQdByNode.Length) ? prevQdByNode[i] : 0f;
            float plNow = (plCur != null && i < plCur.Length) ? plCur[i] : 0f;
            float qdNow = (qdCur != null && i < qdCur.Length) ? qdCur[i] : 0f;

            features.Add(plNow);
            features.Add(qdNow);
            features.Add(plPrev);
            features.Add(qdPrev);

            int stateIndex = 0;
            switch (data.tunnelState)
            {
                case TunnelController.TunnelState.HALF_HOLD:
                    stateIndex = 1;
                    break;
                case TunnelController.TunnelState.HOLD:
                    stateIndex = 2;
                    break;
                case TunnelController.TunnelState.FAULT:
                    stateIndex = 3;
                    break;
                case TunnelController.TunnelState.RUN:
                default:
                    stateIndex = 0;
                    break;
            }

            float qCountFeature;
            float qCapFeature;

            if (normalizeQueueFeatures)
            {
                float cap = Mathf.Max(1f, data.queueCapacity);
                qCountFeature = Mathf.Clamp01(data.queueCount / cap);
                qCapFeature = (queueCapacityNormMax > 0f)
                    ? Mathf.Clamp01(data.queueCapacity / queueCapacityNormMax)
                    : 0f;
            }
            else
            {
                qCountFeature = data.queueCount;
                qCapFeature = data.queueCapacity;
            }

            float distNorm = 0f;
            if (includeRobotDistance && hasRobot && data.tunnel != null)
            {
                Vector3 nodePos = data.tunnel.transform.position;
                float dx = nodePos.x - robotPos.x;
                float dz = nodePos.z - robotPos.z;
                float dist = Mathf.Sqrt(dx * dx + dz * dz);

                float scale = Mathf.Max(1e-3f, distanceNormScale);
                distNorm = Mathf.Clamp01(dist / scale);
            }

            features.Add((float)stateIndex);
            features.Add(qCountFeature);
            features.Add(qCapFeature);
            if (includeRobotDistance)
                features.Add(distNorm);
        }

        return features.ToArray();
    }

    int[] GetNextCandidateNodeIds()
    {
        if (repairTaskManager == null)
            return Array.Empty<int>();

        return repairTaskManager.GetPendingCandidateNodeIds();
    }


    float GetInstantReward(
        out float plT, out float qdT, out float btT, out float srT,
        out float plN, out float qdN, out float btN, out float srN)
    {
        float PL, QD, BT, SR, EC, RO;
        float PLn, QDn, BTn, SRn, ECn, ROn;

        float r = factoryEnv.ComputeGlobalReward(
            out PL, out QD, out BT, out SR, out EC, out RO,
            out PLn, out QDn, out BTn, out SRn, out ECn, out ROn
        );

        plT = PL;
        qdT = QD;
        btT = BT;
        srT = SR;
        plN = PLn;
        qdN = QDn;
        btN = BTn;
        srN = SRn;

        if (debugLogs)
        {
            Debug.Log($"[DqnAgent] Instant Reward={r:F3} (PL={PL:F1}, QD={QD:F1}, BT={BT:F1})");
        }

        return r;
    }


    // =========================
    // =========================

    /// <summary>
    /// </summary>
    void DebugLogState(string label, float[] state)
    {
        if (state == null)
        {
            Debug.Log($"[DqnAgent] {label}: null");
            return;
        }

        int len = state.Length;
        int n = Mathf.Min(len, Mathf.Max(1, maxStateElementsToLog));

        System.Text.StringBuilder sb = new System.Text.StringBuilder();
        sb.AppendFormat("[DqnAgent] {0} (len={1}) first {2} elems: [", label, len, n);
        for (int i = 0; i < n; i++)
        {
            sb.Append(state[i].ToString("0.000"));
            if (i < n - 1) sb.Append(", ");
        }
        if (len > n) sb.Append(" ...");
        sb.Append("]");

        Debug.Log(sb.ToString());
    }

    /// <summary>
    /// </summary>
    void DebugLogNodeSnapshot()
    {
        if (factoryEnv == null || factoryEnv.Nodes == null)
            return;

        var nodesDict = factoryEnv.Nodes;
        List<int> nodeIds = new List<int>(nodesDict.Keys);
        nodeIds.Sort();

        System.Text.StringBuilder sb = new System.Text.StringBuilder();
        sb.AppendLine("[DqnAgent] Node snapshot --------------------");

        foreach (int id in nodeIds)
        {
            if (!nodesDict.TryGetValue(id, out var data))
                continue;

            if (data.isSpawner)
            {
                sb.AppendFormat("  [Spawner] id={0}, name={1}\n", id, data.name);
                continue;
            }

            float cap = Mathf.Max(1, data.queueCapacity);
            float fillRatio = Mathf.Clamp01((float)data.queueCount / cap);

            bool isSink = (data.tunnel != null && data.tunnel.isSink);
            int supplyCount = (isSink && data.tunnel != null) ? data.tunnel.totalExitedCount : 0;

            sb.AppendFormat(
                "  [Tunnel] id={0}, name={1}, Q={2}/{3} (fill={4:0.00}), State={5}, isSink={6}, supply={7}\n",
                id, data.name, data.queueCount, data.queueCapacity, fillRatio,
                data.tunnelState, isSink ? 1 : 0, supplyCount
            );
        }

        Debug.Log(sb.ToString());
    }
}
