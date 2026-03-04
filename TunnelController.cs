using UnityEngine;
using System.Collections;
using System.Collections.Generic;
using URandom = UnityEngine.Random;

[DisallowMultipleComponent]
public class TunnelController : MonoBehaviour
{
    // ===== Graph Node Id =====
    [Header("Graph Node Id")]
    [Tooltip("FactoryEnvManager?�서 ?�는 ?�드 번호 (Spawner?� ?�속?�게 부??")]
    public int nodeId = -1;

    [Header("Graph Next Nodes (for FactoryEnvManager)")]
    [Tooltip("그래??경로 계산?�으�? ???�널 ?�음??�????�는 ?�널??(Spawner??firstTunnels처럼 ?�동 지??")]
    public TunnelController[] nextTunnelsForGraph;

    // ===== Sink / Throughput (for RL) =====
    [Header("Sink / Throughput (for RL)")]
    [Tooltip("???�널??최종 배출 지???�인 ???��? ?��? (PL(T) 계산??")]
    public bool isSink = false;

    [Tooltip("???�널?�서 지금까지 배출???�품 개수 (RL throughput 계산??")]
    public int totalExitedCount = 0;

    // Per-tunnel throughput count (items dispatched)
    public int totalDispatchedCount = 0;

    // ===== 4-State =====
    // RUN : ?�상
    // HALF_HOLD : ?��? downstream�?막힌 ?�태(부�??�체)
    // HOLD : ?�전 ?�체 (?�달/?�폰 중단)
    // FAULT : 고장 ?�태
    public enum TunnelState { RUN, HALF_HOLD, HOLD, FAULT }

    // ===== Failure Model =====
    public enum FailureModel
    {
        Constant,   // ?�균 개수 기반 고정 hazard (지??기하 ?�태)
        Gaussian,   // "�?개�??�서 ??고장?�는지"�?가?�시?�으�?모델�?
        Exponential // ?�균 개수 기반 지??분포 (개수가 ?�수�?고장 ?�명 ?�덤)
    }

    [Header("State (4-state)")]
    [SerializeField] private TunnelState state = TunnelState.RUN;
    public TunnelState State => state;

    public bool IsRun => state == TunnelState.RUN;
    public bool IsHalfHold => state == TunnelState.HALF_HOLD;
    public bool IsHold => state == TunnelState.HOLD;
    public bool IsFault => state == TunnelState.FAULT;

    // ===== Failure Model Config (Items-based) =====
    [Header("Failure Model (?�널 고장 모델 ?�택)")]
    [SerializeField] private FailureModel failureModel = FailureModel.Constant;

    [Tooltip("true�??�품 개수 기반 ?�률 고장???�용, false�??�나리오 ?�에???��? ForceFail�??�용")]
    public bool useItemFailure = true;

    [Header("Failure - Constant (Items-based)")]
    [Tooltip("?�균 �?개의 ?�품??처리?�면 고장?��? (지??기하 분포 기반)")]
    public float constantMeanItemsToFailure = 200f;

    [Header("Failure - Gaussian (Items-based)")]
    [Tooltip("?�균 �?개의 ?�품??처리?�을 ??고장?????�는지 (μ)")]
    public float gaussianMeanItems = 200f;

    [Tooltip("고장 발생 ?�품 개수 분포???��??�차 (?)")]
    public float gaussianStdItems = 50f;

    [Tooltip("Gaussian 모델?�서 최소 보장 ?�품 개수 (?�무 ?��? �?방�?)")]
    public int gaussianMinItems = 10;

    [Header("Failure - Exponential (Items-based)")]
    [Tooltip("?�균 �?개의 ?�품??처리?�면 고장?��? (지??분포 ?�균 M)")]
    public float exponentialMeanItems = 300f;

    [Tooltip("Exponential 모델?�서 최소 보장 ?�품 개수")]
    public int exponentialMinItems = 5;

    [Header("Failure Items Tracking (Debug)")]
    [Tooltip("마�?�?고장/?�리 ?�후 처리???�품 개수")]
    [SerializeField] private int itemsSinceLastFailure = 0;

    [Tooltip("?�번 ?�이?�에??고장??발생??목표 ?�품 개수 (itemsSinceLastFailure가 ??값에 ?�달?�면 FAULT)")]
    [SerializeField] private int nextFailureAtItem = int.MaxValue;

    [Header("Dispatch Tempo (optional)")]
    [Tooltip("??번에 �?개까지 ?�보?��? (?�에??최�? pop 개수)")]
    public int dispatchPerTick = 1;

    [Tooltip("??방출 ?�이 기본 간격(�?. spawn interval처럼 ?�작.")]
    public float dispatchCooldown = 0.5f;

    [Header("Wiring")]
    public QueueZone queue;
    public Transform afterTunnelPoint;

    [Header("Auto Repair (Fixed Delay, Test)")]
    [Tooltip("체크 ??FAULT 진입 ??fixedRepairDelay �????�동 ?�리, ?�제 ???�동 ?�리 ?�음")]
    public bool autoRepairFixedDelay = true;
    public float fixedRepairDelay = 15f;
    public KeyCode debugRepairKey = KeyCode.R;

    // ===== Visual =====
    [Header("Status Visual")]
    [SerializeField] private Renderer statusRenderer;
    [SerializeField] private string colorProperty = "_Color";
    [SerializeField] private Color okColor = new Color(0.2f, 0.8f, 0.3f, 1f);
    // HALF HOLD ?�상 고정 (#FF6100)
    [SerializeField] private Color halfHoldColor = new Color(1f, 97f / 255f, 0f, 1f);
    [SerializeField] private Color holdColor = new Color(1f, 0.82f, 0.1f, 1f);
    [SerializeField] private Color failColor = new Color(0.95f, 0.2f, 0.2f, 1f);
    [SerializeField] private bool blinkOnFail = true;
    [SerializeField, Range(0.1f, 5f)] private float blinkPeriod = 1f;
    [SerializeField, Range(0f, 5f)] private float emissionBoost = 1.5f;

    [Header("Downstream (children)")]
    [Tooltip("?�류 ?�파/참조�??�한 ?�식 ?�널??(?�스?�터?�서 ?�래�?")]
    [SerializeField] private TunnelController[] downstreamTunnels;
    public TunnelController[] DownstreamTunnels => downstreamTunnels;

    [Header("Downstream (spawners)")]
    [Tooltip("???�널??HOLD/RESUME ?�호�?받아 ?�폰??멈출 Spawner??")]
    [SerializeField] private ProductSpawner[] downstreamSpawners;
    public ProductSpawner[] DownstreamSpawners => downstreamSpawners;

    [Header("Branch children (optional, for junction tunnels etc.)")]
    [Tooltip("갈림�??�후??붙는 ?�식 ?�널??(부�??�체(HALF_HOLD) ?�단??")]
    [SerializeField] private TunnelController[] branchChildren;
    // FactoryEnvManager?�서 바로 ?�기 ?�한 ?�로?�티
    public TunnelController[] BranchChildren => branchChildren;

    [Header("Hold propagation (self based)")]
    [Tooltip("??채�? 비율 기반?�로 ?�신/?�식?�게 HOLD/RESUME ?�파?��? ?��?")]
    [SerializeField] private bool enableHoldPropagation = true;

    [Tooltip("??비율 ?�하�?비면 RESUME ?�파 (?�스?�리?�스)")]
    [SerializeField, Range(0f, 1f)] private float resumeFillRatioThreshold = 0.25f;

    [Tooltip("Q+R / Capacity 가 ??비율 ?�상?�고 ?�식???��? 막�? ?�으�?HALF_HOLD")]
    [SerializeField, Range(0f, 1f)] private float halfHoldRatioThreshold = 0.5f;

    [Header("External Hold (Upstream ??Me)")]
    [Tooltip("?�류?�서 받�? HOLD/RESUME ?�호�??��?지 ?��?")]
    [SerializeField] private bool obeyUpstreamHold = true;

    [Tooltip("?��? HOLD 참조 개수(복수 ?�류 지??")]
    [SerializeField] private int upstreamHoldRefs = 0;

    [Header("Road Count (Upstream Zones)")]
    [Tooltip("?�널 ???�로 ??Product 개수�??�는 Trigger Zone??(복수 가??")]
    [SerializeField] private RoadProductCounter[] upstreamRoadZones;

    // ===== Debug =====
    [Header("Debug Log")]
    [SerializeField] private bool debugLogs = true;
    [SerializeField] private bool debugVerbose = false;

    // ===== Drain pacing =====
    [Header("Drain Pacing (Queue ??Belt)")]
    [SerializeField] private float resumeExtraDelay = 0f;
    private float nextDrainAt = 0f;

    private bool holdSent = false;

    [SerializeField] private bool isFailed = false;
    public bool IsFailed => isFailed;

    Coroutine repairCo;
    Coroutine blinkCo;
    Material instMat;

    // Box-Muller??캐시
    bool hasSpareNormal = false;
    float spareNormal = 0f;

    void Awake()
    {
        if (statusRenderer != null)
            instMat = statusRenderer.material;
        ApplyStatusVisual();

        // ?�작 ??고장 ?�명 초기??
        ResetFailureCounters();
    }

    void OnDestroy()
    {
        if (repairCo != null) StopCoroutine(repairCo);
        if (blinkCo != null) StopCoroutine(blinkCo);
        if (instMat != null)
        {
#if UNITY_EDITOR
            DestroyImmediate(instMat);
#else
            Destroy(instMat);
#endif
        }
    }

    void Update()
    {
        if (Input.GetKeyDown(debugRepairKey))
            ForceRepair();

        // ?��? HOLD가 걸려 ?�으�?강제 HOLD
        if (obeyUpstreamHold && upstreamHoldRefs > 0 && !IsFault && state == TunnelState.RUN)
        {
            EnterHold();
        }

        // RUN / HALF_HOLD / (HOLD ?��?�??��? HOLD???�제??경우) ????방출 ?�용
        if (!IsFault && queue != null && !queue.IsEmpty &&
            (IsRun || IsHalfHold || (IsHold && upstreamHoldRefs == 0)))
        {
            if (Time.time >= nextDrainAt)
                TryDrainQueue();
        }

        // === Q(?? + R(?�로 ??product ?? 기반 HOLD/RESUME ?�파 ===
        if (enableHoldPropagation && queue != null)
        {
            float fillRatio = queue.FillRatio;

            // 1) HOLD ?�파 조건 (Q + R 기�?)
            if (!holdSent)
            {
                int current = queue.Count;              // Q
                int predicted = GetPredictedQueueLoad();  // Q + R
                int incoming = Mathf.Max(0, predicted - current); // R
                bool shouldSendHold = false;

                if (debugLogs && debugVerbose)
                {
                    string tag = IsFault ? "[FAULT]" : "[QUEUE]";
                    Debug.Log(Format($"{tag} HOLD 체크 ??Q={current}, R={incoming}, Total={predicted} / Capacity={queue.Capacity}"));
                }

                if (queue.Capacity > 0 && predicted >= queue.Capacity)
                {
                    shouldSendHold = true;
                }

                if (shouldSendHold)
                {
                    if (debugLogs)
                    {
                        string tag = IsFault ? "[FAULT]" : "[QUEUE]";
                        Debug.Log(Format($"{tag} HOLD ?�파 ??Q={current}, R={incoming}, Total={predicted} / Capacity={queue.Capacity}"));
                    }

                    // HALF_HOLD ?�태?�서???�기 ?�태�?HOLD�??�리지 ?�고,
                    // ?�류(?�식/?�포???�게�?HOLD�??�파.
                    if (!IsHalfHold)
                    {
                        EnterHold();
                    }

                    NotifyChildrenHold();
                    holdSent = true;
                }
            }

            // 2) RESUME ?�파 조건 (FillRatio 기반, ??기반 HOLD ?�제)
            if (holdSent && fillRatio <= resumeFillRatioThreshold)
            {
                if (debugLogs)
                {
                    Debug.Log(Format($"RESUME ?�파 ??Fill={fillRatio:0.00}, Threshold={resumeFillRatioThreshold:0.00}"));
                }

                // ?�식?�에�?"??기반 HOLD ?�제" ?�리�?
                NotifyChildrenResume();

                // ???�널????기반 HOLD ?�래그만 ?�림
                holdSent = false;

                // 브랜치�? ?�는 ?�순 ?�인?�면 ?�기??바로 RUN 복구
                if (!IsFault && upstreamHoldRefs == 0 &&
                    (branchChildren == null || branchChildren.Length == 0))
                {
                    EnterRun(withResumeDelay: false);
                }
            }
        }

        // === 갈림�??�식 ?�태 기반 HALF_HOLD / HOLD / RUN ?�정 ===
        UpdateHalfHoldByBranchChildren();
    }

    // ===== ?�널 진입 =====
    public void OnProductArrive(PathFollower follower, Transform point)
    {
        if (!follower) return;

        // ?�품 개수 기반 고장 체크 (?�나리오?�서??useItemFailure=false�?꺼둘 ???�음)
        if (useItemFailure && !IsFault)
        {
            itemsSinceLastFailure++;

            if (itemsSinceLastFailure >= nextFailureAtItem)
            {
                if (debugLogs)
                {
                    Debug.Log(Format($"[FAIL] itemsSinceLastFailure={itemsSinceLastFailure}, target={nextFailureAtItem}"));
                }

                SetFailed(true);   // ?�동 고장?� ??�� SetFailed 경로�?
            }
        }

        // HOLD/FAULT/HALF_HOLD?�면 ?�에 ?�재
        if (IsFault || IsHold || IsHalfHold)
        {
            HandleArrivalWhileBuffered(follower);
            return;
        }
    }

    void HandleArrivalWhileBuffered(PathFollower follower)
    {
        if (queue == null)
        {
            follower.Pause();
            return;
        }

        if (queue.TryTakeTailSlot(out var slot))
        {
            follower.ReleaseAllReservations();
            follower.transform.SetPositionAndRotation(slot.position, slot.rotation);
            follower.enabled = false;
            queue.Enqueue(follower, slot);
        }
        else
        {
            follower.Pause();
        }
    }

    // === Reservable과의 과거 ?�동: ???�상 ?��? ?��?�? 컴파???�러 방�?�??�한 ?��? ===
    public void OnUpstreamPathEnter(PathFollower follower)
    {
        // ?�거???�환?? ?�무 것도 ????
    }

    // ===== ??방출 =====
    // ===== ??방출 =====
    void TryDrainQueue(bool force = false)
    {
        if (queue == null || queue.IsEmpty) return;
        if (IsFault) return;

        // 방출 ???�태�?기억: '?��? HOLD???�고, ??로직 ?�문??HOLD �? ?��?
        bool wasLocalHold = IsHold && upstreamHoldRefs == 0;

        int max = Mathf.Max(1, dispatchPerTick);
        int sent = 0;

        while (!queue.IsEmpty && sent < max)
        {
            if (!queue.TryPopHead(out var follower, out var slot))
                break;
            if (!follower) continue;

            follower.ReleaseAllReservations();

            // ?�제 ?�치 ?�동
            if (afterTunnelPoint != null)
                follower.transform.SetPositionAndRotation(afterTunnelPoint.position, afterTunnelPoint.rotation);

            // ???�기??throughput 카운???�던 코드 ?�거
            // if (isSink) { totalExitedCount++; }

            follower.enabled = true;
            follower.Resume();
            totalDispatchedCount++;
            sent++;
        }

        if (sent > 0)
        {
            if (wasLocalHold)
            {
                // ?�만 RUN, 쿨다?��? 그�?�??��?
                EnterRun(withResumeDelay: false);
            }

            // HALF_HOLD???�는 방출 ?�포�??�리�?쿨다??2�?
            float effectiveCooldown = dispatchCooldown;
            if (state == TunnelState.HALF_HOLD)
            {
                effectiveCooldown *= 2f;
            }

            float cd = force ? 0f : Mathf.Max(0f, effectiveCooldown);
            nextDrainAt = Time.time + cd;
        }
    }


    // ===== ?�패 / ?�리 =====
    public void ForceFail() => SetFailed(true);

    /// <summary>
    /// ?��?(로봇, ?�버�??????�서 강제�??�리?????�용.
    /// ?�동 ?�리 코루?�이 ?�고 ?�으�?멈추�? FAULT ?�태�??�제?�다.
    /// </summary>
    public void ForceRepair()
    {
        // ?��? 고장 ?�태가 ?�니�??�무 것도 ????
        if (!IsFault && !isFailed)
            return;

        if (repairCo != null)
        {
            StopCoroutine(repairCo);
            repairCo = null;
        }
        SetFailed(false);
    }

    void SetFailed(bool failed)
    {
        if (isFailed == failed) return;
        isFailed = failed;

        if (failed)
        {
            EnterFault();
        }
        else
        {
            // ?�리?�면 ?�품 개수 기반 카운???�명 리셋
            ResetFailureCounters();

            if (IsFault)
            {
                if (upstreamHoldRefs > 0)
                {
                    SetState(TunnelState.HOLD);
                }
                else
                {
                    SetState(TunnelState.RUN);
                    ArmResumeDelay();
                }
            }
            else
            {
                ApplyStatusVisual();
            }
        }
    }

    void ApplyStatusVisual()
    {
        if (instMat == null && statusRenderer != null)
            instMat = statusRenderer.material;
        if (instMat == null) return;

        Color targetColor = okColor;
        if (IsFault) targetColor = failColor;
        else if (IsHold) targetColor = holdColor;
        else if (IsHalfHold) targetColor = halfHoldColor;

        if (instMat.HasProperty(colorProperty))
            instMat.SetColor(colorProperty, targetColor);

        if (blinkOnFail)
        {
            if (IsFault)
            {
                if (blinkCo == null)
                    blinkCo = StartCoroutine(CoBlink());
            }
            else
            {
                if (blinkCo != null)
                {
                    StopCoroutine(blinkCo);
                    blinkCo = null;
                }
                if (instMat.IsKeywordEnabled("_EMISSION"))
                    instMat.DisableKeyword("_EMISSION");
            }
        }
    }

    // ===== ?�태 ?�환 =====
    void SetState(TunnelState newState)
    {
        if (state == newState) return;
        state = newState;
        ApplyStatusVisual();
    }

    public void EnterRun(bool withResumeDelay)
    {
        if (IsFault) return;

        SetState(TunnelState.RUN);
        if (withResumeDelay)
        {
            ArmResumeDelay();
        }
    }

    public void EnterHalfHold()
    {
        if (IsFault) return;
        SetState(TunnelState.HALF_HOLD);
    }

    public void EnterHold()
    {
        if (state == TunnelState.FAULT) return;
        SetState(TunnelState.HOLD);
    }

    public void EnterFault()
    {
        if (IsFault) return;

        SetState(TunnelState.FAULT);

        // ??체크?�어 ?�을 ?�만 ?�동 ?�리 코루???�작
        if (autoRepairFixedDelay)
        {
            if (repairCo != null)
                StopCoroutine(repairCo);
            repairCo = StartCoroutine(CoAutoRepair());
        }
    }

    IEnumerator CoAutoRepair()
    {
        yield return new WaitForSeconds(fixedRepairDelay);
        SetFailed(false);
    }

    // ===== ?�파 =====
    public void NotifyChildrenHold()
    {
        if (downstreamTunnels != null)
            foreach (var t in downstreamTunnels) t?.OnUpstreamHold(this);

        if (downstreamSpawners != null)
            foreach (var s in downstreamSpawners) s?.OnUpstreamHold();
    }

    public void NotifyChildrenResume()
    {
        if (downstreamTunnels != null)
            foreach (var t in downstreamTunnels) t?.OnUpstreamResume(this);

        if (downstreamSpawners != null)
            foreach (var s in downstreamSpawners) s?.OnUpstreamResume();
    }

    // ?�류?�서 HOLD ?�호�?받았????
    public void OnUpstreamHold(TunnelController parent)
    {
        upstreamHoldRefs = Mathf.Max(0, upstreamHoldRefs + 1);

        if (obeyUpstreamHold)
        {
            // ?�류?�서 HOLD가 ?�어?�면 ?�만 HOLD�??�환.
            // ????Q+R)가 �?차는 ?�간?�만 Update() ??Q+R 로직??
            // ?�시 NotifyChildrenHold()�??�출?�서 �??�음 ?�류�?HOLD�?만든??
            // (계단??back-pressure)
            EnterHold();
            // ?�기?????�상 NotifyChildrenHold()�?바로 ?�출?��? ?�는??
        }
    }

    // ?�류?�서 RESUME ?�호�?받았????
    public void OnUpstreamResume(TunnelController parent)
    {
        upstreamHoldRefs = Mathf.Max(0, upstreamHoldRefs - 1);

        if (upstreamHoldRefs == 0 && !IsFault && state == TunnelState.HOLD)
        {
            holdSent = false;
            EnterRun(withResumeDelay: true);
            NotifyChildrenResume();
        }
    }

    // ===== 갈림�?HALF_HOLD ?�정 =====
    void UpdateHalfHoldByBranchChildren()
    {
        if (branchChildren == null || branchChildren.Length == 0)
            return;

        int active = 0;
        int blocked = 0;
        int available = 0;

        foreach (var child in branchChildren)
        {
            if (child == null) continue;
            active++;

            if (child.IsHold || child.IsFault)
                blocked++;
            else
                available++;
        }

        if (active == 0) return;

        // queue가 ?�으�??�전 방식 그�?�? ?�식 state�?보고 ?�단
        if (queue == null || queue.Capacity <= 0)
        {
            // ?�식 모두 막힘 ???�도 HOLD (?�전 ?��?)
            if (blocked == active)
            {
                EnterHold();
                return;
            }

            // ?��?�?막힘, ?��????�아?�음 ??HALF_HOLD
            if (blocked > 0 && available > 0)
            {
                EnterHalfHold();
                return;
            }

            // ?��? ?�용 가???�태?�고, ?�류 HOLD???�고, ?��? 보낸 HOLD???�니�?RUN
            if (available == active && upstreamHoldRefs == 0 && !IsFault && !holdSent)
            {
                EnterRun(withResumeDelay: false);
            }

            return;
        }

        // ?�기부?�는 queue(Q+R) ?�력까�? 같이 고려?�는 로직
        int predicted = GetPredictedQueueLoad(); // Q + R
        float ratio = queue.Capacity > 0 ? (float)predicted / queue.Capacity : 0f;

        // ?�식 모두 막히�?ratio ?��??�이 무조�?HOLD
        if (blocked == active)
        {
            EnterHold();
            return;
        }

        // ?�️ ?��?�?막힘, ?��????�아?�음 ????�� HALF_HOLD (ratio?� 무�?)
        if (blocked > 0 && available > 0)
        {
            EnterHalfHold();
            return;
        }

        // ?�식 ???�아?�음 + ?�류 HOLD ?�고 + ?��? ??기반 HOLD ??보낸 ?�태 ??RUN 복�?
        if (available == active && upstreamHoldRefs == 0 && !IsFault && !holdSent)
        {
            EnterRun(withResumeDelay: false);
        }
    }

    IEnumerator CoBlink()
    {
        if (instMat == null) yield break;

        instMat.EnableKeyword("_EMISSION");
        float t = 0f;

        while (state == TunnelState.FAULT)
        {
            t += Time.deltaTime;
            float s = 0.5f + 0.5f * Mathf.Sin((t / Mathf.Max(0.01f, blinkPeriod)) * Mathf.PI * 2f);
            if (instMat.HasProperty("_EmissionColor"))
                instMat.SetColor("_EmissionColor", failColor * (emissionBoost * s));
            yield return null;
        }

        if (instMat.IsKeywordEnabled("_EMISSION"))
            instMat.DisableKeyword("_EMISSION");
    }

#if UNITY_EDITOR
    void OnDrawGizmos()
    {
        Color c = okColor;
        if (IsFault) c = failColor;
        else if (IsHold) c = holdColor;
        else if (IsHalfHold) c = halfHoldColor;

        Gizmos.color = c;
        Gizmos.DrawWireCube(transform.position, new Vector3(1, 1, 1));

        if (afterTunnelPoint != null)
        {
            Gizmos.color = Color.cyan;
            Gizmos.DrawLine(transform.position, afterTunnelPoint.position);
        }
    }
#endif

    // ?�재 ??개수 + "?�널 ???�로 존들 ?�에 ?�는 ?�들(R)" ?�산
    int GetPredictedQueueLoad()
    {
        if (queue == null)
            return 0;

        int current = queue.Count;  // Q

        int incoming = 0;           // R
        if (upstreamRoadZones != null)
        {
            for (int i = 0; i < upstreamRoadZones.Length; i++)
            {
                var zone = upstreamRoadZones[i];
                if (zone != null)
                    incoming += zone.Count;
            }
        }

        int total = current + incoming; // Q + R

        if (debugLogs && debugVerbose)
        {
            Debug.Log(Format($"[PREDICT] Q={current}, R={incoming}, Total={total} / Capacity={queue.Capacity}"));
        }

        return total;
    }

    // ===== Failure Items ?�명 리셋 & ?�플�?=====
    // ===== Failure Items ?�명 리셋 & ?�플�?=====
    void ResetFailureCounters()
    {
        itemsSinceLastFailure = 0;

        if (useItemFailure)
        {
            nextFailureAtItem = SampleNextFailureItem();
        }
        else
        {
            // ?�나리오 모드 ?�에???�률 고장 ???�는 ?�실??고장 ???�게 막아??
            nextFailureAtItem = int.MaxValue;
        }

        if (debugLogs)
        {
            Debug.Log(Format($"[FAILURE RESET] nextFailureAtItem={nextFailureAtItem} (model={failureModel}, useItemFailure={useItemFailure})"));
        }
    }

    int SampleNextFailureItem()
    {
        switch (failureModel)
        {
            case FailureModel.Constant:
                return SampleConstantItems();

            case FailureModel.Gaussian:
                return SampleGaussianItems();

            case FailureModel.Exponential:
                return SampleExponentialItems();
        }

        return int.MaxValue; // ?�실??고장 ????
    }

    int SampleConstantItems()
    {
        // ?�균 M개당 ??�?고장 ??지??기하 분포�?근사
        if (constantMeanItemsToFailure <= 0f)
            return int.MaxValue;

        float M = Mathf.Max(1f, constantMeanItemsToFailure);
        float u = Mathf.Clamp01(URandom.value);
        u = Mathf.Max(u, 1e-6f);

        // 지?�분?? N ~ Exp(1/M)
        float x = -Mathf.Log(u) * M;
        int n = Mathf.Max(1, Mathf.RoundToInt(x));
        return n;
    }

    int SampleGaussianItems()
    {
        if (gaussianStdItems <= 0f)
            return Mathf.Max(gaussianMinItems, 1);

        float mu = Mathf.Max(1f, gaussianMeanItems);
        float sig = Mathf.Max(1f, gaussianStdItems);

        float g = NextStandardNormal(); // ?�균 0, 분산 1
        float x = mu + sig * g;

        int n = Mathf.Max(gaussianMinItems, Mathf.RoundToInt(x));
        return n;
    }

    int SampleExponentialItems()
    {
        if (exponentialMeanItems <= 0f)
            return int.MaxValue;

        float M = Mathf.Max(1f, exponentialMeanItems);
        float u = Mathf.Clamp01(URandom.value);
        u = Mathf.Max(u, 1e-6f);

        float x = -Mathf.Log(u) * M; // Exp(1/M)
        int n = Mathf.Max(exponentialMinItems, Mathf.RoundToInt(x));
        return n;
    }

    // ?��? ?�규분포 ?�플 (Box-Muller)
    float NextStandardNormal()
    {
        if (hasSpareNormal)
        {
            hasSpareNormal = false;
            return spareNormal;
        }

        float u1 = Mathf.Clamp01(URandom.value);
        float u2 = Mathf.Clamp01(URandom.value);

        u1 = Mathf.Max(u1, 1e-6f);

        float r = Mathf.Sqrt(-2f * Mathf.Log(u1));
        float theta = 2f * Mathf.PI * u2;

        float z0 = r * Mathf.Cos(theta);
        float z1 = r * Mathf.Sin(theta);

        spareNormal = z1;
        hasSpareNormal = true;

        return z0;
    }

    // ===== Helpers =====
    void ArmResumeDelay()
    {
        float extra = Mathf.Max(0f, resumeExtraDelay);
        nextDrainAt = Time.time + extra;
    }

    string Format(string msg) => $"[TunnelController:{name}] {msg}";
}
