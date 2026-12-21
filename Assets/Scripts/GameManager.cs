using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;

/// <summary>
/// Central game director: state machine, score/lives/waves, projectile and
/// explosion pools, manual AABB hit resolution for the XY gameplay plane,
/// camera shake, pause/restart.
/// </summary>
public partial class GameManager : MonoBehaviour
{
    public enum StateType { Ready, Playing, GameOver }

    public StateType State { get; private set; } = StateType.Ready;
    public PlayerController Player { get; private set; }
    public EnemyWaveDirector Director { get; private set; }
    public MysteryUfo Ufo { get; private set; }
    public HUD Hud { get; private set; }
    public AudioManager Audio { get; private set; }

    public float PlayerBulletSpeed = 13f;
    public float EnemyBombSpeed => Mathf.Min(7.5f, 5.2f + (wave - 1) * 0.25f);
    public float PlayerStartY => -3.90f;
    public float GroundY => -4.62f;
    public float TopY => Cam != null ? Cam.orthographicSize : 5f;
    public float BottomY => -TopY;
    public float HalfWidth => Cam != null ? Cam.orthographicSize * Cam.aspect : 8.5f;
    public int Wave => wave;
    /// <summary>Background scroll multiplier: cruise speed rises slightly each wave.</summary>
    public float ScrollSpeedFactor => Mathf.Min(1.6f, 1f + (wave - 1) * 0.08f);

    private Camera cam;
    private Camera Cam => cam != null ? cam : (cam = Camera.main);
    private Vector3 camBasePos;

    private int score;
    private int highScore;
    private int lives;
    private int wave = 1;
    private bool extraLifeAwarded;
    private const int ExtraLifeAt = 1500;
    private const string HighScoreKey = "SpaceInvadersHighScore";

    private bool isPaused;
    private int bannerSeq;
    private float trauma;
    private float ufoTimer = 20f;

    private readonly ObjectPool<Projectile> bulletPool = new();
    private readonly ObjectPool<Projectile> bombPool = new();
    private readonly ObjectPool<ExplosionEffect> explosionPool = new();
    private readonly ObjectPool<Pickup> pickupPool = new();
    private readonly ObjectPool<FxPuff> muzzlePool = new();
    private readonly ObjectPool<FxPuff> muzzleSmokePool = new();
    private readonly ObjectPool<FxPuff> trailPool = new();
    private readonly ObjectPool<FloatingText> floatingPool = new();
    private Transform poolRoot;

    private static readonly int[] UfoPoints = { 50, 100, 150, 200, 300 };
    private void Awake()
    {
        cam = Camera.main;
        if (cam != null) camBasePos = cam.transform.position;
        EnsureRefs();
        if (Hud != null)
        {
            Hud.ResumeClicked += ResumeFromPauseMenu;
            Hud.ExitClicked += ExitGame;
        }
    }

    /// <summary>Resolves the scene's single instances once; the scene is the composition root.</summary>
    private void EnsureRefs()
    {
        Player = Require(FindAnyObjectByType<PlayerController>());
        Director = Require(FindAnyObjectByType<EnemyWaveDirector>());
        Ufo = Require(FindAnyObjectByType<MysteryUfo>());
        Audio = Require(FindAnyObjectByType<AudioManager>());
        Hud = Require(FindAnyObjectByType<HUD>());
    }

    /// <summary>Fails loudly instead of silently creating missing objects at runtime.</summary>
    private static T Require<T>(T reference) where T : Object
    {
        if (reference == null)
            Debug.LogError($"[SpaceInvaders] SampleScene is missing its {typeof(T).Name}. Gameplay needs exactly one instance in the scene.");
        return reference;
    }

    private void Start()
    {
        poolRoot = new GameObject("Pools").transform;
        poolRoot.SetParent(transform, false);

        FxTextures.Preload();
        for (int i = 0; i < 32; i++) GetProjectile(ProjectileKind.PlayerBullet);
        for (int i = 0; i < 10; i++) GetProjectile(ProjectileKind.EnemyBomb);
        for (int i = 0; i < 24; i++) explosionPool.Add(CreateExplosion());
        for (int i = 0; i < 8; i++) muzzlePool.Add(CreateMuzzlePuff(i));
        for (int i = 0; i < 10; i++) muzzleSmokePool.Add(CreateMuzzleSmokePuff(i));
        for (int i = 0; i < 32; i++) trailPool.Add(CreateTrailPuff(i));
        for (int i = 0; i < 12; i++) floatingPool.Add(CreateFloatingText());

        highScore = PlayerPrefs.GetInt(HighScoreKey, 0);
        UpdateHud();
        StartGame();
    }

    // ---------- public helpers used by other scripts ----------

    public float BombInterval() => Mathf.Max(0.45f, 1.15f - (wave - 1) * 0.12f);

    public void AddScore(int points)
    {
        score += points;
        if (score > highScore)
        {
            highScore = score;
            PlayerPrefs.SetInt(HighScoreKey, highScore);
            PlayerPrefs.Save();
        }
        if (!extraLifeAwarded && score >= ExtraLifeAt)
        {
            extraLifeAwarded = true;
            lives++;
            if (Audio != null) Audio.PlayExtraLife();
        }
        UpdateHud();
    }

    public void AddCameraShake(float amount)
    {
        trauma = Mathf.Clamp01(trauma + amount);
    }

    public void ScheduleUfo()
    {
        ufoTimer = Random.Range(18f, 28f);
    }

    // ---------- game flow ----------

    public void OnPlayerDeath()
    {
        lives--;
        UpdateHud();
        trauma = Mathf.Max(trauma, 0.7f);
        if (lives > 0)
            StartCoroutine(RespawnRoutine());
        else
            GameOver("GAME OVER");
    }

    private IEnumerator RespawnRoutine()
    {
        if (Player != null) Player.HideForRespawn();
        yield return new WaitForSeconds(1.5f);
        if (State == StateType.Playing && Player != null)
            Player.Revive();
    }

    private void GameOver(string reason)
    {
        State = StateType.GameOver;
        if (Director != null) Director.Active = false;
        if (Ufo != null) Ufo.gameObject.SetActive(false);
        DeactivateAllProjectiles();
        if (Hud != null)
            Hud.ShowMessage(reason, $"SCORE {score}   ·   PRESS R TO PLAY AGAIN");
    }

    private void StartGame()
    {
        StopAllCoroutines();
        isPaused = false;
        Time.timeScale = 1f;
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;
        if (Hud != null) Hud.SetPauseMenuVisible(false);
        score = 0;
        lives = 3;
        wave = 1;
        extraLifeAwarded = false;
        DeactivateAllProjectiles();
        if (Ufo != null) Ufo.gameObject.SetActive(false);
        if (Director != null)
        {
            Director.ClearAll();
            Director.Active = false;
        }
        if (Player != null) Player.ResetForNewGame();
        UpdateHud();
        BeginWave("WAVE 1", "DEFEND EARTH!");
    }

    /// <summary>
    /// Starts a wave instantly (no transition pause): the banner is cosmetic
    /// and fades on its own while play continues.
    /// </summary>
    private void BeginWave(string bannerMain, string bannerSub)
    {
        Director.StartWave(wave);
        ScheduleUfo();
        if (Player != null && Player.IsAlive)
            Player.transform.position = new Vector3(0f, PlayerStartY, 0f);
        Director.Active = true;
        State = StateType.Playing;
        if (Hud != null) Hud.ShowMessage(bannerMain, bannerSub);
        StartCoroutine(BannerFadeRoutine(++bannerSeq));
    }

    private IEnumerator BannerFadeRoutine(int seq)
    {
        yield return new WaitForSeconds(1.4f);
        if (seq == bannerSeq && !isPaused && Hud != null) Hud.ClearMessage();
    }

    private void UpdateHud()
    {
        if (Hud == null) return;
        Hud.SetScore(score);
        Hud.SetHighScore(highScore);
        Hud.SetLives(lives);
        Hud.SetWave(wave);
        Hud.SetWeaponDisplay(Player != null ? Player.CurrentWeapon : WeaponType.Blaster,
            Player != null ? Player.ShotLevel : 1);
    }

    private void TogglePause()
    {
        if (State != StateType.Playing) return;
        if (Player != null) Player.StopLaserFx();
        isPaused = !isPaused;
        Time.timeScale = isPaused ? 0f : 1f;

        // While paused the player needs a usable mouse for the menu buttons;
        // unlocking + showing the cursor also guarantees clicks reach the UI.
        Cursor.lockState = CursorLockMode.None;
        Cursor.visible = true;

        if (Hud != null)
        {
            if (isPaused)
            {
                Hud.ShowMessage("PAUSED", "PRESS ESC OR CLICK A BUTTON");
                Hud.SetPauseMenuVisible(true);
            }
            else Hud.ClearMessage();
        }
    }

    /// <summary>Pause-menu Resume button: unpauses exactly like pressing Esc.</summary>
    public void ResumeFromPauseMenu()
    {
        if (isPaused) TogglePause();
    }

    /// <summary>Pause-menu Exit button: quits the built game (stops Play Mode in the Editor).</summary>
    public void ExitGame()
    {
#if UNITY_EDITOR
        UnityEditor.EditorApplication.isPlaying = false;
#else
        Application.Quit();
#endif
    }

    private void Update()
    {
        Keyboard keyboard = Keyboard.current;
        if (keyboard != null)
        {
            if (keyboard.escapeKey.wasPressedThisFrame || keyboard.pKey.wasPressedThisFrame)
                TogglePause();
            if (keyboard.rKey.wasPressedThisFrame)
                StartGame();
        }

        if (trauma > 0.001f && Cam != null)
        {
            Vector2 offset = Random.insideUnitCircle * trauma * 0.18f;
            Cam.transform.position = camBasePos + new Vector3(offset.x, offset.y, 0f);
            trauma = Mathf.Max(0f, trauma - Time.unscaledDeltaTime * 1.4f);
        }
        else if (Cam != null && Cam.transform.position != camBasePos)
        {
            Cam.transform.position = camBasePos;
        }

        if (State != StateType.Playing) return;

        if (Hud != null && Director != null)
            Hud.SetBossHealth(Director.BossHealthFraction, Director.BossName);

        if (Director != null && Director.IsWaveFinished)
        {
            Director.Active = false;
            DeactivateAllProjectiles();
            if (Ufo != null) Ufo.gameObject.SetActive(false);
            wave++;
            UpdateHud();
            BeginWave($"WAVE {wave}", "GET READY…");
            return;
        }

        if (Ufo != null && !Ufo.IsActive)
        {
            ufoTimer -= Time.deltaTime;
            if (ufoTimer <= 0f)
            {
                if (Director == null || Director.AliveCount <= 50)
                {
                    int points = UfoPoints[Random.Range(0, UfoPoints.Length)];
                    Ufo.Spawn(HalfWidth, points);
                }
                else
                {
                    ScheduleUfo();
                }
            }
        }
    }
}
