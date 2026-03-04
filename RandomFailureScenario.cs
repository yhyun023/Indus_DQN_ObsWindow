using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// Failure scenario scheduler.
/// - Default mode: random A/B/C scenarios (3/2/1 faults)
/// - Fixed mode: user-defined fixed set (recommended: 10 scenarios x 3 node ids)
/// </summary>
public class RandomFailureScenario : MonoBehaviour
{
    [Serializable]
    public class FixedScenarioTriple
    {
        public int nodeId1 = -1;
        public int nodeId2 = -1;
        public int nodeId3 = -1;

        public IEnumerable<int> EnumerateNodeIds()
        {
            yield return nodeId1;
            yield return nodeId2;
            yield return nodeId3;
        }
    }

    [Header("References")]
    public FactoryEnvManager factoryEnv;

    [Header("Mode")]
    [Tooltip("Use fixed node-id scenarios instead of random A/B/C")]
    public bool useFixedEpisodeSet = false;

    [Tooltip("Fixed scenarios in one episode (recommended: 10 entries, each 3 node ids)")]
    public List<FixedScenarioTriple> fixedEpisodeScenarios = new List<FixedScenarioTriple>();

    [Tooltip("Target fault count in fixed mode (default: 3)")]
    public int fixedFaultsPerScenario = 3;

    [Header("Random Scenario Settings")]
    public int cycleCountA = 5; // 3 faults
    public int cycleCountB = 5; // 2 faults
    public int cycleCountC = 5; // 1 fault

    [Tooltip("Delay between scenarios (seconds)")]
    public float delayBetweenScenarios = 10f;

    [Header("Clean Scenario (random mode only)")]
    public int cleanEveryNScenarios = 5;
    public float cleanDuration = 30f;
    public List<ProductSpawner> spawners = new List<ProductSpawner>();

    [Header("Fault Candidate Tunnels (Optional)")]
    public List<TunnelController> faultCandidates = new List<TunnelController>();

    [Header("Debug")]
    public bool debugLogs = true;

    private readonly List<TunnelController> allTunnels = new List<TunnelController>();
    private readonly List<TunnelController> currentFaults = new List<TunnelController>();
    private readonly Dictionary<int, TunnelController> tunnelByNodeId = new Dictionary<int, TunnelController>();

    private bool scenarioActive = false;
    private float nextScenarioStartTime = 0f;

    private int remainingA;
    private int remainingB;
    private int remainingC;

    private bool cleanActive = false;
    private float cleanEndTime = 0f;
    private int scenariosCompletedSinceLastClean = 0;

    private int fixedScenarioCursor = 0;
    private int fixedEpisodeIndex = 1;

    private readonly Dictionary<ProductSpawner, ProductSpawner.SpawnerState> spawnerStateBackup
        = new Dictionary<ProductSpawner, ProductSpawner.SpawnerState>();

    void Start()
    {
        if (factoryEnv == null)
            factoryEnv = FactoryEnvManager.Instance;

        if (factoryEnv == null)
        {
            Debug.LogError("[RandomFailureScenario] FactoryEnvManager reference is missing.");
            enabled = false;
            return;
        }

        allTunnels.Clear();
        tunnelByNodeId.Clear();

        if (factoryEnv.tunnels != null)
        {
            foreach (var t in factoryEnv.tunnels)
            {
                if (t == null || t.nodeId < 0) continue;

                t.useItemFailure = false;
                allTunnels.Add(t);
                tunnelByNodeId[t.nodeId] = t;
            }
        }

        if (allTunnels.Count == 0)
        {
            Debug.LogError("[RandomFailureScenario] No valid tunnels found.");
            enabled = false;
            return;
        }

        if (spawners == null || spawners.Count == 0)
            spawners = new List<ProductSpawner>(FindObjectsOfType<ProductSpawner>());

        ResetCycleCounts();
        StartNewScenario();
    }

    void Update()
    {
        if (cleanActive)
        {
            if (Time.time >= cleanEndTime)
                EndCleanScenario();
            return;
        }

        if (!scenarioActive)
        {
            if (Time.time >= nextScenarioStartTime)
                StartNewScenario();
            return;
        }

        bool allRepaired = true;
        for (int i = 0; i < currentFaults.Count; i++)
        {
            var t = currentFaults[i];
            if (t != null && t.IsFault)
            {
                allRepaired = false;
                break;
            }
        }

        if (allRepaired)
        {
            scenarioActive = false;
            nextScenarioStartTime = Time.time + delayBetweenScenarios;
            scenariosCompletedSinceLastClean++;

            if (debugLogs)
            {
                Debug.Log($"[RandomFailureScenario] Scenario repaired. Next starts after {delayBetweenScenarios:F1}s");
            }
        }
    }

    private void ResetCycleCounts()
    {
        remainingA = cycleCountA;
        remainingB = cycleCountB;
        remainingC = cycleCountC;
    }

    private int DecideFaultCountForNextScenario()
    {
        if (remainingA <= 0 && remainingB <= 0 && remainingC <= 0)
            ResetCycleCounts();

        List<int> candidates = new List<int>();
        if (remainingA > 0) candidates.Add(3);
        if (remainingB > 0) candidates.Add(2);
        if (remainingC > 0) candidates.Add(1);

        if (candidates.Count == 0)
            return 1;

        int faultsThisScenario = candidates[UnityEngine.Random.Range(0, candidates.Count)];

        if (faultsThisScenario == 3) remainingA--;
        else if (faultsThisScenario == 2) remainingB--;
        else remainingC--;

        return faultsThisScenario;
    }

    void StartNewScenario()
    {
        if (useFixedEpisodeSet)
        {
            StartFixedScenario();
            return;
        }

        if (cleanEveryNScenarios > 0 && scenariosCompletedSinceLastClean >= cleanEveryNScenarios)
        {
            StartCleanScenario();
            return;
        }

        currentFaults.Clear();

        int faultsPerScenario = DecideFaultCountForNextScenario();
        List<TunnelController> pool = (faultCandidates != null && faultCandidates.Count > 0)
            ? faultCandidates
            : allTunnels;

        List<TunnelController> shuffled = new List<TunnelController>(pool);
        for (int i = 0; i < shuffled.Count; i++)
        {
            int j = UnityEngine.Random.Range(i, shuffled.Count);
            var tmp = shuffled[i];
            shuffled[i] = shuffled[j];
            shuffled[j] = tmp;
        }

        int count = Mathf.Min(faultsPerScenario, shuffled.Count);
        for (int i = 0; i < count; i++)
            ApplyFault(shuffled[i]);

        scenarioActive = true;

        if (debugLogs)
            Debug.Log($"[RandomFailureScenario] Random scenario started. faults={currentFaults.Count}");
    }

    void StartFixedScenario()
    {
        currentFaults.Clear();

        if (fixedEpisodeScenarios == null || fixedEpisodeScenarios.Count == 0)
        {
            Debug.LogWarning("[RandomFailureScenario] Fixed mode is enabled but fixedEpisodeScenarios is empty. Fallback to random mode.");
            useFixedEpisodeSet = false;
            StartNewScenario();
            return;
        }

        if (fixedScenarioCursor >= fixedEpisodeScenarios.Count)
        {
            fixedScenarioCursor = 0;
            fixedEpisodeIndex++;
            if (debugLogs)
                Debug.Log($"[RandomFailureScenario] Fixed episode advanced -> episode={fixedEpisodeIndex}");
        }

        FixedScenarioTriple entry = fixedEpisodeScenarios[fixedScenarioCursor];
        fixedScenarioCursor++;

        HashSet<int> usedNodeIds = new HashSet<int>();
        foreach (int nodeId in entry.EnumerateNodeIds())
        {
            if (nodeId < 0 || usedNodeIds.Contains(nodeId))
                continue;

            if (TryGetTunnelByNodeId(nodeId, out TunnelController tunnel))
            {
                ApplyFault(tunnel);
                usedNodeIds.Add(nodeId);
            }
            else if (debugLogs)
            {
                Debug.LogWarning($"[RandomFailureScenario] Fixed nodeId not found: {nodeId}");
            }
        }

        int target = Mathf.Max(1, fixedFaultsPerScenario);
        if (currentFaults.Count < target)
        {
            List<TunnelController> pool = (faultCandidates != null && faultCandidates.Count > 0)
                ? faultCandidates
                : allTunnels;

            for (int i = 0; i < pool.Count && currentFaults.Count < target; i++)
            {
                var t = pool[i];
                if (t == null || usedNodeIds.Contains(t.nodeId))
                    continue;

                ApplyFault(t);
                usedNodeIds.Add(t.nodeId);
            }
        }

        scenarioActive = true;

        if (debugLogs)
        {
            string ids = string.Join(",", currentFaults.ConvertAll(t => t != null ? t.nodeId.ToString() : "null"));
            Debug.Log($"[RandomFailureScenario] Fixed scenario started. episode={fixedEpisodeIndex}, index={fixedScenarioCursor}/{fixedEpisodeScenarios.Count}, nodeIds=[{ids}]");
        }
    }

    bool TryGetTunnelByNodeId(int nodeId, out TunnelController tunnel)
    {
        if (tunnelByNodeId.TryGetValue(nodeId, out tunnel) && tunnel != null)
            return true;

        tunnel = null;
        return false;
    }

    void ApplyFault(TunnelController t)
    {
        if (t == null) return;

        t.autoRepairFixedDelay = false;

        if (t.IsFault)
            t.ForceRepair();

        t.ForceFail();

        if (!currentFaults.Contains(t))
            currentFaults.Add(t);
    }

    private void StartCleanScenario()
    {
        scenarioActive = false;
        currentFaults.Clear();

        BackupSpawnerStates();
        SetSpawnersForceStop(true);

        cleanActive = true;
        cleanEndTime = Time.time + cleanDuration;
        scenariosCompletedSinceLastClean = 0;

        if (debugLogs)
            Debug.Log($"[RandomFailureScenario] CLEAN started. duration={cleanDuration:F1}s");
    }

    private void EndCleanScenario()
    {
        cleanActive = false;

        SetSpawnersForceStop(false);
        RestoreSpawnerStates();

        nextScenarioStartTime = Time.time + delayBetweenScenarios;

        if (debugLogs)
            Debug.Log($"[RandomFailureScenario] CLEAN ended. Next scenario in {delayBetweenScenarios:F1}s");
    }

    private void SetSpawnersForceStop(bool stop)
    {
        if (spawners == null) return;

        for (int i = 0; i < spawners.Count; i++)
        {
            var sp = spawners[i];
            if (sp == null) continue;
            sp.ForceStopSpawning(stop);
        }
    }

    private void BackupSpawnerStates()
    {
        spawnerStateBackup.Clear();
        if (spawners == null) return;

        for (int i = 0; i < spawners.Count; i++)
        {
            var sp = spawners[i];
            if (sp == null) continue;

            ProductSpawner.SpawnerState st = ProductSpawner.SpawnerState.RUN;
            if (sp.IsHold) st = ProductSpawner.SpawnerState.HOLD;
            else if (sp.IsHalfHold) st = ProductSpawner.SpawnerState.HALF_HOLD;

            spawnerStateBackup[sp] = st;
        }
    }

    private void RestoreSpawnerStates()
    {
        if (spawnerStateBackup == null || spawnerStateBackup.Count == 0) return;

        foreach (var kv in spawnerStateBackup)
        {
            var sp = kv.Key;
            if (sp == null) continue;
            sp.SetState(kv.Value);
        }

        spawnerStateBackup.Clear();
    }
}
