using System.Collections.Generic;
using UnityEngine;

public enum BombType { Impact, Timed }

// Impact bombs detonate immediately; timed bombs start their fuse on impact.
[RequireComponent(typeof(Rigidbody), typeof(SphereCollider))]
[AddComponentMenu("Arena/Falling Bomb")]
public sealed class FallingBomb : MonoBehaviour
{
    private static readonly List<FallingBomb> active = new List<FallingBomb>();
    public static IReadOnlyList<FallingBomb> Active => active;
    public int NetworkId { get; set; }
    private bool IsAuthority => !OnlineMatch.IsRunning || OnlineMatch.IsHost;
    private float networkSyncTimer;
    private const float SyncInterval = 0.1f;
    private float stepStartY;
    private bool playerPauseUsed;
    private float pauseLeft;
    private float[] nextPushTime;
    private Vector3 networkTarget;
    private float networkMoveLeft;

    private void OnEnable() => active.Add(this);

    private BombDropper owner;
    private Rigidbody body;
    private SphereCollider blastCollider;
    private float fallAcceleration;
    private bool exploded;
    private bool fuseStarted;
    private float fuseDuration;
    private float fuseRemaining;
    private float lifetimeRemaining;
    private readonly List<FlashSurface> flashSurfaces = new List<FlashSurface>();
    private MaterialPropertyBlock colorProperties;

    private struct FlashSurface
    {
        public Renderer Renderer;
        public int MaterialIndex;
        public string ColorProperty;
        public Color BaseColor;
    }
    private AudioSource countdownAudio;
    private bool countdownPaused;

    public BombType Type { get; private set; }
    // A timed bomb's fuse: whether it has started, and how much is left (1 to 0).
    public bool FuseLit => fuseStarted && !exploded;
    public float FuseLeft => fuseDuration > 0f ? Mathf.Clamp01(fuseRemaining / fuseDuration) : 0f;

    public void Initialize(BombDropper dropper, float acceleration, float lifetime,
        BombType type = BombType.Impact, float fuseSeconds = 3f)
    {
        owner = dropper;
        body = GetComponent<Rigidbody>();
        blastCollider = GetComponent<SphereCollider>();
        fallAcceleration = acceleration;
        Type = type;
        lifetimeRemaining = Mathf.Max(0.1f, lifetime);
        fuseDuration = Mathf.Max(0.1f, fuseSeconds);
        fuseRemaining = fuseDuration;
        if (Type == BombType.Timed)
        {
            stepStartY = body.position.y;
            countdownAudio = GetComponent<AudioSource>();
            CacheFlashSurfaces();
        }
    }

    private void Update()
    {
        if (exploded || owner == null) return;
        if (!owner.CanRun)
        {
            if (countdownAudio != null && countdownAudio.isPlaying)
            {
                countdownAudio.Pause();
                countdownPaused = true;
            }
            return;
        }
        if (countdownPaused && countdownAudio != null)
        {
            countdownAudio.UnPause();
            countdownPaused = false;
        }

        if (fuseStarted)
        {
            // Once armed, the fuse takes precedence over airborne cleanup.
            fuseRemaining -= Time.deltaTime;
            if (fuseRemaining <= 0f)
            {
                fuseRemaining = 0f;
                if (IsAuthority)
                {
                    Detonate(transform.position);
                    return;
                }
                // Client countdowns are cosmetic. Only the host's Boom message
                // applies terrain damage and player damage.
            }
            if (OnlineMatch.IsRunning && OnlineMatch.IsHost)
            {
                networkSyncTimer -= Time.deltaTime;
                if (networkSyncTimer <= 0f)
                {
                    OnlineMatch.SendBombFuse(NetworkId, body.position, fuseRemaining);
                    networkSyncTimer = SyncInterval;
                }
            }

            // Flash faster as the countdown approaches zero.
            float elapsed = fuseDuration - fuseRemaining;
            float flashSpeed = Mathf.Lerp(4f, 12f, 1f - fuseRemaining / fuseDuration);
            float flash = Mathf.PingPong(elapsed * flashSpeed, 1f);
            SetCountdownFlash(flash);
        }
        else
        {
            lifetimeRemaining -= Time.deltaTime;
            if (lifetimeRemaining <= 0f) Destroy(gameObject);
        }
    }

    // Controller.Move can step through a dynamic sphere before the physics
    // solver gets a turn. Cap the jump at the sphere/capsule contact height.
    internal static float LimitPlayerRise(CharacterController player, Vector3 motion)
    {
        float rise = motion.y;
        Bounds capsule = player.bounds;
        float radius = capsule.extents.x;
        float headY = capsule.max.y - radius;
        foreach (FallingBomb bomb in active)
        {
            if (bomb.Type != BombType.Timed || bomb.exploded || bomb.blastCollider == null) continue;
            Bounds sphere = bomb.blastCollider.bounds;
            if (sphere.center.y <= headY || sphere.min.y > capsule.max.y + rise) continue;
            float dx = sphere.center.x - capsule.center.x - motion.x;
            float dz = sphere.center.z - capsule.center.z;
            float reach = radius + sphere.extents.x;
            float heightSquared = reach * reach - dx * dx - dz * dz;
            if (heightSquared <= 0f) continue;
            float gap = sphere.center.y - headY - Mathf.Sqrt(heightSquared);
            rise = Mathf.Min(rise, Mathf.Max(0f, gap));
        }
        return rise;
    }

    private void FixedUpdate()
    {
        if (exploded || body == null || owner == null || !owner.CanRun) return;
        if (body.isKinematic)
        {
            if (networkMoveLeft > 0f)
            {
                body.MovePosition(Vector3.Lerp(body.position, networkTarget, Time.fixedDeltaTime / networkMoveLeft));
                networkMoveLeft -= Time.fixedDeltaTime;
            }
            return;
        }
        if (Type == BombType.Timed)
        {
            stepStartY = body.position.y;
            if (pauseLeft > 0.0001f)
            {
                pauseLeft -= Time.fixedDeltaTime;
                body.constraints |= RigidbodyConstraints.FreezePositionY;
                return;
            }
            if ((body.constraints & RigidbodyConstraints.FreezePositionY) != 0)
                body.constraints &= ~RigidbodyConstraints.FreezePositionY;
        }
        body.AddForce(Vector3.down * fallAcceleration, ForceMode.Acceleration);
    }

    private void OnCollisionStay(Collision collision)
    {
        if (Type == BombType.Timed && !exploded && owner != null && owner.CanRun)
            HandlePlayerContact(collision);
    }

    private void HandlePlayerContact(Collision collision)
    {
        if (body.isKinematic || !(collision.collider is CharacterController player)) return;
        // The solver may already have moved the sphere up before the callback.
        if (body.position.y > stepStartY)
        {
            Vector3 position = body.position;
            position.y = stepStartY;
            body.position = position;
        }
        if (body.linearVelocity.y > 0f) body.linearVelocity = new Vector3(body.linearVelocity.x, 0f, 0f);
        for (int i = 0; i < collision.contactCount; i++)
        {
            if (collision.GetContact(i).normal.y < 0.15f) continue;
            if (IsAuthority && player.TryGetComponent(out ArenaPlayerController target))
            {
                int slot = target.PlayerNumber - 1;
                nextPushTime ??= new float[4];
                if (Time.time >= nextPushTime[slot])
                {
                    nextPushTime[slot] = Time.time + 0.35f;
                    Bounds sphere = blastCollider.bounds;
                    if (target.IsRemote)
                        OnlineMatch.SendBombPush(slot, sphere.center, sphere.extents.x, owner.TimedPushSpeed);
                    else
                        target.PushAside(sphere.center, sphere.extents.x, owner.TimedPushSpeed);
                }
            }
            if (!playerPauseUsed)
            {
                playerPauseUsed = true;
                pauseLeft = owner.TimedPlayerPause;
                body.linearVelocity = Vector3.zero;
                networkSyncTimer = 0f;
            }
            break;
        }
    }

    private void OnCollisionEnter(Collision collision)
    {
        if (exploded || owner == null || !owner.CanRun) return;
        if (Type == BombType.Timed) HandlePlayerContact(collision);
        if (!IsAuthority) return;
        if (collision.collider.GetComponentInParent<GroundRubble>() != null) return;

        if (Type == BombType.Timed)
        {
            // Further collisions never restart the countdown. Keep physics active
            // so the bomb can fall again if the ground underneath is destroyed.
            if (!fuseStarted)
            {
                fuseStarted = true;
                if (countdownAudio != null) countdownAudio.Play();
                if (OnlineMatch.IsRunning)
                {
                    OnlineMatch.SendBombFuse(NetworkId, body.position, fuseRemaining);
                    networkSyncTimer = SyncInterval;
                }
            }
            return;
        }

        Vector3 point = collision.contactCount > 0
            ? collision.GetContact(0).point : transform.position;
        Detonate(point);
    }

    private void Detonate(Vector3 point)
    {
        if (TryCommitDetonation(point)) owner.Explode(point, Type);
    }

    internal bool TryDetonateFromBlast(Vector2 center, float radius, out Vector3 point)
    {
        point = default;
        if (exploded || !isActiveAndEnabled || blastCollider == null ||
            (!fuseStarted && lifetimeRemaining <= 0f)) return false;

        point = transform.TransformPoint(blastCollider.center);
        Vector3 scale = transform.lossyScale;
        float colliderRadius = blastCollider.radius *
            Mathf.Max(Mathf.Abs(scale.x), Mathf.Max(Mathf.Abs(scale.y), Mathf.Abs(scale.z)));
        float reach = radius + colliderRadius;
        return ((Vector2)point - center).sqrMagnitude <= reach * reach && TryCommitDetonation(point);
    }

    private bool TryCommitDetonation(Vector3 point)
    {
        if (exploded || owner == null || !owner.CanRun || !IsAuthority) return false;
        exploded = true;
        if (countdownAudio != null) countdownAudio.Stop();
        if (OnlineMatch.IsRunning)
            OnlineMatch.SendExplosion(NetworkId, new Vector2(point.x, point.y), Type, owner.GetExplosionScale(Type));
        Destroy(gameObject);
        return true;
    }

    public void ApplyNetworkFuse(Vector3 position, float remaining)
    {
        if (exploded || IsAuthority || Type != BombType.Timed) return;
        if (!fuseStarted)
        {
            fuseStarted = true;
            fuseDuration = Mathf.Max(0.1f, remaining);
            if (countdownAudio != null) countdownAudio.Play();
        }
        fuseRemaining = Mathf.Max(0f, remaining);
        if (!body.isKinematic)
        {
            // While armed, the visual follows the host instead of simulating
            // different player collisions or unsupported ground on each client.
            body.collisionDetectionMode = CollisionDetectionMode.Discrete;
            body.constraints = RigidbodyConstraints.FreezeRotation | RigidbodyConstraints.FreezePositionZ;
            body.isKinematic = true;
            body.position = position;
            transform.position = position;
            return;
        }
        networkTarget = position;
        networkMoveLeft = SyncInterval;
    }

    private void OnDestroy()
    {
        if (owner != null) owner.ForgetNetworkBomb(NetworkId);
    }

    private void OnDisable()
    {
        active.Remove(this);
        // Round cleanup disables bombs before destroying them.
        if (countdownAudio != null) countdownAudio.Stop();
        countdownPaused = false;
    }

    private void CacheFlashSurfaces()
    {
        colorProperties = new MaterialPropertyBlock();
        flashSurfaces.Clear();
        foreach (Renderer renderer in GetComponentsInChildren<Renderer>(true))
        {
            if (!(renderer is MeshRenderer) && !(renderer is SkinnedMeshRenderer)) continue;
            Material[] materials = renderer.sharedMaterials;
            for (int i = 0; i < materials.Length; i++)
            {
                Material material = materials[i];
                if (material == null) continue;
                string property = material.HasProperty("_BaseColor") ? "_BaseColor"
                    : material.HasProperty("_Color") ? "_Color" : null;
                if (property == null) continue;
                flashSurfaces.Add(new FlashSurface
                {
                    Renderer = renderer,
                    MaterialIndex = i,
                    ColorProperty = property,
                    BaseColor = material.GetColor(property)
                });
            }
        }
    }

    private void SetCountdownFlash(float amount)
    {
        foreach (FlashSurface surface in flashSurfaces)
        {
            if (surface.Renderer == null) continue;
            colorProperties.Clear();
            surface.Renderer.GetPropertyBlock(colorProperties, surface.MaterialIndex);
            Color color = Color.Lerp(surface.BaseColor, Color.white, amount * 0.7f);
            color.a = surface.BaseColor.a;
            colorProperties.SetColor(surface.ColorProperty, color);
            surface.Renderer.SetPropertyBlock(colorProperties, surface.MaterialIndex);
        }
    }
}
