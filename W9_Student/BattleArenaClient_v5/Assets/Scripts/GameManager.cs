using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;

namespace BattleArena
{
    /// <summary>
    /// 협동 미로 탈출 — 게임 매니저
    ///
    /// ═══════════════════════════════════════════════════
    /// 수업 때 쓴 BattleArenaClient_v5 를 우리 팀 게임으로 바꾼 것입니다.
    ///
    ///   그대로 쓴 것   NetworkClient(3주차 TCP 길이+JSON) · UdpNetworkClient 뼈대(5주차)
    ///                  예측 · 보정(6주차) · 상대 보간(5주차) · 코드로 만드는 UI/스프라이트
    ///   바꾼 것       격자 맵 → 서버가 보내준 미로 (벽 · 장애물 · 종점)
    ///                 60초 판 → 두 명이 종점에 모두 도착하면 클리어
    ///                 아이템 판정 → 코인 (먹는 판정은 여전히 서버)
    ///   새로 넣은 것   닉네임 입력 → 스테이지 고르기 → 자동 매칭 → 게임 → 결과 · 랭킹
    ///
    /// 화면 흐름
    ///   Title(닉네임) → Lobby(스테이지) → Waiting(상대 기다림) → Playing → Result → Lobby
    ///
    /// ★ 판정은 전부 서버가 합니다 (6주차 서버 권위)
    ///   벽에 막히는 것만 예측에서 같이 계산하고, 장애물 · 코인 · 종점은 서버 답을 기다립니다.
    /// ═══════════════════════════════════════════════════
    /// </summary>
    public class GameManager : MonoBehaviour
    {
        private enum Phase { Title, Lobby, Waiting, Playing, Result }
        private Phase _phase = Phase.Title;

        // ── 네트워크 ──
        private NetworkClient    _network;
        private UdpNetworkClient _udp;
        private int    _myPlayerId;
        private string _nickname = "";

        // ── 스테이지 목록 (NICKNAME_OK 의 Stages "id,이름|id,이름") ──
        private readonly List<int>    _stageIds   = new List<int>();
        private readonly List<string> _stageNames = new List<string>();
        private int _selectedStage = 1;

        // ── 지금 판 ──
        private MazeMap _map;
        private string  _roomCode  = "";
        private int     _stageId;
        private string  _stageName = "";
        private int     _attempt;
        private int     _teamScore;
        private float   _elapsed;
        private bool    _gotState;     // 첫 STATE 가 왔나 (안 왔으면 HELLO 를 다시 보냄)
        private float   _helloTimer;

        private Transform _boardRoot;
        private readonly Dictionary<int, MazePlayer> _players = new Dictionary<int, MazePlayer>();
        private MazePlayer _me;
        private readonly Dictionary<Vector2Int, GameObject> _coins = new Dictionary<Vector2Int, GameObject>();
        private readonly List<GameObject> _movers       = new List<GameObject>();
        private readonly List<Vector3>    _moverTargets = new List<Vector3>();

        // ═══════════════════════════════════════════════
        // 6주차 클라이언트 예측 (v5 그대로)
        //
        //   키를 누름 → 화면을 먼저 움직임 (예측) → 서버로 보냄 → STATE 가 오면 맞춰봄 (보정)
        //
        //   예측은 "서버도 같은 결과를 낼 것이다" 라는 가정이라 서버와 같은 규칙으로 계산해야 합니다.
        //   미로에는 벽이 생겼으니 StepGrid 에도 벽 검사를 넣었습니다. (v5 주석에 "나중에 벽이 생기면
        //   이 함수에도 같이 넣어야 합니다" 라고 적혀 있던 자리)
        // ═══════════════════════════════════════════════
        private struct PendingInput
        {
            public int Seq;
            public int Dx;
            public int Dy;
        }

        private readonly List<PendingInput> _pendingInputs = new List<PendingInput>();
        private bool  _predictOn = true;
        private int   _corrections;
        private int   _lastAck;
        private float _moveTimer;

        // ── UI ──
        private Text _statusText;
        private Text _stageText;
        private Text _scoreText;
        private Text _timeText;
        private Text _predictText;
        private Text _helpText;
        private Text _chatLogText;
        private Text _bannerText;
        private float _bannerTimer;
        private readonly List<string> _chatLines = new List<string>();

        private GameObject _titlePanel;
        private InputField _nickInput;
        private Text       _titleMessage;

        private GameObject _lobbyPanel;
        private Transform  _stageListRoot;
        private Text       _lobbyMessage;
        private Text       _rankingText;

        private GameObject _resultPanel;
        private Text       _resultText;
        private Text       _resultRankText;

        private InputField _chatInput;

        // ═══════════════════════════════════════
        // 시작
        // ═══════════════════════════════════════
        private void Start()
        {
            SetupCamera(10, 8);
            BuildUI();
            ShowTitle("닉네임을 입력하고 Enter 를 누르세요.");

            // 실행 인자 -nick 홍길동 이 있으면 바로 접속 (같은 PC 에서 둘 띄워 볼 때 편함)
            string argNick = NicknameFromArgs();
            if (!string.IsNullOrEmpty(argNick))
            {
                _nickInput.text = argNick;
                Connect();
            }
        }

        private static string NicknameFromArgs()
        {
            string[] args = System.Environment.GetCommandLineArgs();
            for (int i = 0; i < args.Length - 1; i++)
                if (args[i] == "-nick" && !string.IsNullOrWhiteSpace(args[i + 1]))
                    return args[i + 1];
            return "";
        }

        /// <summary>
        /// 처음 보여 줄 닉네임
        ///   에디터는 한 번 정한 이름을 계속 쓰고 (PlayerPrefs),
        ///   빌드한 exe 는 실행할 때마다 새 이름 (같은 PC 에서 둘 띄워도 안 겹치게) — v5 와 같음
        /// </summary>
        private static string DefaultNickname()
        {
#if UNITY_EDITOR
            string saved = PlayerPrefs.GetString("CoopMaze.Nickname", "");
            if (!string.IsNullOrEmpty(saved)) return saved;
#endif
            return "Player" + Random.Range(100, 999);
        }

        // ═══════════════════════════════════════
        // 접속 (3주차)
        // ═══════════════════════════════════════
        private async void Connect()
        {
            string nick = _nickInput.text.Trim();
            if (nick.Length < GameConfig.NICK_MIN || nick.Length > GameConfig.NICK_MAX)
            {
                _titleMessage.text  = $"닉네임은 {GameConfig.NICK_MIN}~{GameConfig.NICK_MAX}자로 해 주세요.";
                _titleMessage.color = GameConfig.ColorBad;
                return;
            }

            CloseConnection();

            _titleMessage.text  = "서버에 접속하는 중...";
            _titleMessage.color = GameConfig.ColorDim;

            _network = new NetworkClient();
            bool ok = await _network.ConnectAsync(nick);   // 접속하자마자 NICKNAME_REQ 를 보냅니다

            if (!ok)
            {
                _network = null;
                _titleMessage.text  = "서버에 접속하지 못했습니다. 서버를 먼저 실행해 주세요.";
                _titleMessage.color = GameConfig.ColorBad;
                SetStatus("● 서버 미연결", GameConfig.ColorBad);
            }
        }

        /// <summary>
        /// 이전 연결 정리
        ///   ★ 안 하면 서버에 옛 TCP 세션이 남아서 "이미 접속 중인 닉네임" 이 됩니다 (v5 재접속 주석과 같은 이유)
        /// </summary>
        private void CloseConnection()
        {
            _network?.Disconnect();
            _udp?.Stop();
            _network    = null;
            _udp        = null;
            _myPlayerId = 0;
        }

        private void OnApplicationQuit() => CloseConnection();
        private void OnDestroy()         => CloseConnection();

        // ═══════════════════════════════════════
        // 매 프레임
        // ═══════════════════════════════════════
        private void Update()
        {
            ProcessServerMessages();

            // 서버가 끊기면 처음 화면으로
            if (_phase != Phase.Title && (_network == null || !_network.IsConnected))
            {
                ClearBoard();
                CloseConnection();
                ShowTitle("서버와 연결이 끊겼습니다. 서버를 확인하고 다시 접속하세요.");
                SetStatus("● 서버 미연결", GameConfig.ColorBad);
                return;
            }

            if (_phase == Phase.Playing)
            {
                SendHelloUntilState();
                ProcessState();
                ProcessMovers();
                Interpolate();

                _elapsed += Time.deltaTime;
                _timeText.text = $"{_elapsed:0.0}초";
            }

            UpdateBanner();
            UpdatePredictText();

            // 입력칸에 글자를 치는 중이면 게임 키는 안 받습니다
            bool typing = (_chatInput != null && _chatInput.isFocused) ||
                          (_nickInput != null && _nickInput.isFocused && _phase != Phase.Title);
            if (typing) return;

            HandleKeys();
        }

        private void HandleKeys()
        {
            switch (_phase)
            {
                case Phase.Title:
                    if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)) Connect();
                    if (Input.GetKeyDown(KeyCode.Escape)) Quit();
                    break;

                case Phase.Lobby:
                    for (int i = 0; i < _stageIds.Count && i < 9; i++)
                        if (Input.GetKeyDown(KeyCode.Alpha1 + i)) RequestMatch(_stageIds[i]);
                    if (Input.GetKeyDown(KeyCode.L)) RequestRanking(_selectedStage);
                    if (Input.GetKeyDown(KeyCode.Escape)) Quit();
                    break;

                case Phase.Waiting:
                    if (Input.GetKeyDown(KeyCode.Escape)) CancelMatch();
                    break;

                case Phase.Playing:
                    if (Input.GetKeyDown(KeyCode.Escape)) { LeaveGame(); return; }
                    if (Input.GetKeyDown(KeyCode.T))
                    {
                        _chatInput.gameObject.SetActive(true);
                        _chatInput.ActivateInputField();
                        return;
                    }
                    if (Input.GetKeyDown(KeyCode.P))
                    {
                        _predictOn = !_predictOn;
                        _corrections = 0;
                        AddChat(_predictOn ? "예측 ON — 키를 누르면 바로 움직입니다"
                                           : "예측 OFF — 서버 답이 와야 움직입니다");
                    }
                    HandleMove();
                    break;

                case Phase.Result:
                    if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.Space)) ShowLobby("");
                    if (Input.GetKeyDown(KeyCode.R)) RequestMatch(_stageId);   // 같은 스테이지 한 번 더
                    if (Input.GetKeyDown(KeyCode.L)) { ShowLobby(""); RequestRanking(_stageId); }
                    break;
            }
        }

        private static void Quit()
        {
#if UNITY_EDITOR
            UnityEditor.EditorApplication.isPlaying = false;
#else
            Application.Quit();
#endif
        }

        // ═══════════════════════════════════════
        // 서버 → 클라 (TCP)
        //   수신은 백그라운드 쓰레드, 처리는 여기 메인 쓰레드 (3주차)
        // ═══════════════════════════════════════
        private void ProcessServerMessages()
        {
            if (_network == null) return;

            // OnNicknameFail 이 연결을 닫으면 _network 가 null 이 되므로 매번 확인
            while (_network != null && _network.TryGetMessage(out string json))
            {
                int type = JsonUtilityWrapper.GetInt(json, "Type");

                switch (type)
                {
                    case 2:  OnNicknameOk(json);   break;   // NICKNAME_OK
                    case 3:  OnNicknameFail(json); break;   // NICKNAME_FAIL

                    case 6:  // CHAT_ECHO
                        AddChat($"{JsonUtilityWrapper.GetString(json, "Nickname")} : {JsonUtilityWrapper.GetString(json, "Message")}");
                        break;

                    case 40: // NOTICE
                        AddChat(JsonUtilityWrapper.GetString(json, "Message"));
                        break;

                    case 11: // MATCH_WAIT
                        _phase = Phase.Waiting;
                        _lobbyMessage.text  = JsonUtilityWrapper.GetString(json, "Message") + "\n(ESC : 취소)";
                        _lobbyMessage.color = GameConfig.ColorCoin;
                        break;

                    case 20: OnGameStart(json);   break;   // GAME_START
                    case 21: OnCoinPicked(json);  break;   // COIN_PICKED
                    case 22: OnPlayerDied(json);  break;   // PLAYER_DIED
                    case 23: OnPlayerArrived(json); break; // PLAYER_ARRIVED
                    case 24: OnStageClear(json);  break;   // STAGE_CLEAR
                    case 25: OnPartnerLeft(json); break;   // PARTNER_LEFT
                    case 26: OnClearRank(json);   break;   // CLEAR_RANK
                    case 31: OnRanking(json);     break;   // RANKING
                }
            }
        }

        private void OnNicknameOk(string json)
        {
            _myPlayerId = JsonUtilityWrapper.GetInt(json, "PlayerId");
            _nickname   = JsonUtilityWrapper.GetString(json, "Nickname");

#if UNITY_EDITOR
            PlayerPrefs.SetString("CoopMaze.Nickname", _nickname);
            PlayerPrefs.Save();
#endif

            // 스테이지 목록 "1,첫 걸음|2,움직이는 벽|3,갈림길"
            _stageIds.Clear();
            _stageNames.Clear();
            foreach (string[] f in Rows.Split(JsonUtilityWrapper.GetString(json, "Stages")))
            {
                if (f.Length < 2 || !int.TryParse(f[0], out int id)) continue;
                _stageIds.Add(id);
                _stageNames.Add(f[1]);
            }
            if (_stageIds.Count > 0) _selectedStage = _stageIds[0];
            BuildStageButtons();

            // UDP 는 접속 하나에 하나만 (시퀀스 번호가 이어져야 하므로)
            _udp?.Stop();
            _udp = new UdpNetworkClient();
            _udp.Start(_myPlayerId);

            SetStatus($"● 서버 연결됨 · {_nickname}", GameConfig.ColorGood);
            AddChat(JsonUtilityWrapper.GetString(json, "Message"));
            ShowLobby("스테이지를 고르면 같은 스테이지를 고른 사람과 자동으로 묶입니다.");
        }

        private void OnNicknameFail(string json)
        {
            string reason = JsonUtilityWrapper.GetString(json, "Reason");
            CloseConnection();

            ShowTitle(reason == "DUPLICATE"
                ? "이미 접속 중인 닉네임입니다. 다른 이름을 써 주세요."
                : "닉네임은 2~12자, 한글 · 영문 · 숫자 · _ 만 쓸 수 있습니다.");
            _titleMessage.color = GameConfig.ColorBad;
        }

        private void OnGameStart(string json)
        {
            GameStartData d = JsonUtility.FromJson<GameStartData>(json);
            if (d == null) return;

            _roomCode  = d.RoomCode;
            _stageId   = d.StageId;
            _stageName = d.StageName;
            _attempt   = d.Attempt;
            _teamScore = 0;
            _elapsed   = 0f;
            _map       = MazeMap.FromRows(d.Map, d.Width, d.Height);

            BuildBoard();
            SpawnPlayers(d.Players);
            SpawnCoins(d.Coins);
            SpawnMovers(d.Movers);

            // 예측 기록 초기화 — 서버도 GAME_START 때 AckSeq 를 마지막 번호로 맞춥니다
            _pendingInputs.Clear();
            _corrections = 0;
            _moveTimer   = 0f;

            // 서버가 내 UDP 주소를 알아야 STATE 를 보내 줍니다
            _udp?.ClearQueues();
            _gotState   = false;
            _helloTimer = 0f;

            _phase = Phase.Playing;
            _titlePanel.SetActive(false);
            _lobbyPanel.SetActive(false);
            _resultPanel.SetActive(false);

            MazePlayer partner = Partner();
            AddChat($"── {_stageName} 시작! 같이 하는 사람 : {(partner != null ? partner.Nickname : "?")} (방 {_roomCode}) ──");
            ShowBanner("둘 다 종점(초록 칸)에 도착하면 클리어!", GameConfig.ColorGood);
            UpdateHud();
        }

        private void OnCoinPicked(string json)
        {
            int who    = JsonUtilityWrapper.GetInt(json, "PlayerId");
            int x      = JsonUtilityWrapper.GetInt(json, "X");
            int y      = JsonUtilityWrapper.GetInt(json, "Y");
            int points = JsonUtilityWrapper.GetInt(json, "Points");
            _teamScore = JsonUtilityWrapper.GetInt(json, "TeamScore");

            var key = new Vector2Int(x, y);
            if (_coins.TryGetValue(key, out GameObject go) && go != null) Destroy(go);
            _coins.Remove(key);

            string name = _players.TryGetValue(who, out MazePlayer p) ? p.Nickname : "?";
            AddChat(who == _myPlayerId ? $"코인 +{points}" : $"{name}님이 코인을 먹었습니다 +{points}");
            UpdateHud();
        }

        /// <summary>
        /// 한 명이라도 장애물에 닿으면 둘 다 새 출발점에서 다시 시작 (기획서 규칙)
        /// 코인도 처음처럼 다시 깔리고, 팀 점수도 0 부터입니다.
        /// </summary>
        private void OnPlayerDied(string json)
        {
            _attempt   = JsonUtilityWrapper.GetInt(json, "Attempt");
            _teamScore = 0;

            var names = new List<string>();
            foreach (string id in JsonUtilityWrapper.GetString(json, "DeadIds").Split(','))
                if (int.TryParse(id, out int pid) && _players.TryGetValue(pid, out MazePlayer p))
                    names.Add(p.IsLocal ? "내가" : p.Nickname + "님이");

            // 새 출발점으로 — 예측 기록도 버립니다 (서버도 이때 AckSeq 를 맞춥니다)
            foreach (string[] f in Rows.Split(JsonUtilityWrapper.GetString(json, "Players")))
            {
                int id = Rows.Int(f, 0);
                if (!_players.TryGetValue(id, out MazePlayer p)) continue;
                p.X = Rows.Int(f, 2);
                p.Y = Rows.Int(f, 3);
                p.Arrived = false;
                p.Target  = _map.ToWorld(p.X, p.Y);
                p.Body.transform.position = p.Target;
                SetArrivedLook(p);
            }
            _pendingInputs.Clear();

            SpawnCoins(JsonUtilityWrapper.GetString(json, "Coins"));

            string who = names.Count > 0 ? string.Join(", ", names) : "누군가";
            AddChat($"{who} 장애물에 닿았습니다 → {_attempt}번째 시도");
            ShowBanner($"{who} 장애물에 닿았어요! 처음부터 다시 ({_attempt}번째 시도)", GameConfig.ColorBad);
            UpdateHud();
        }

        private void OnPlayerArrived(string json)
        {
            int id = JsonUtilityWrapper.GetInt(json, "PlayerId");
            if (!_players.TryGetValue(id, out MazePlayer p)) return;

            p.Arrived = true;
            SetArrivedLook(p);
            AddChat(p.IsLocal ? "종점 도착! 상대를 기다립니다." : $"{p.Nickname}님이 종점에 도착했습니다.");
        }

        private void OnStageClear(string json)
        {
            _phase = Phase.Result;

            int score    = JsonUtilityWrapper.GetInt(json, "TeamScore");
            int ms       = JsonUtilityWrapper.GetInt(json, "ClearTimeMs");
            int attempts = JsonUtilityWrapper.GetInt(json, "Attempts");

            var sb = new System.Text.StringBuilder();
            sb.Append($"{_stageName} 클리어!\n\n");
            sb.Append($"팀 점수 {score}점  ·  {ms / 1000f:0.0}초  ·  {attempts}번째 시도\n\n");

            // Board "id,닉네임,코인,점수,사망|..."
            foreach (string[] f in Rows.Split(JsonUtilityWrapper.GetString(json, "Board")))
            {
                if (f.Length < 5) continue;
                bool me = Rows.Int(f, 0) == _myPlayerId;
                sb.Append($"{f[1]}   코인 {f[2]}개 · {f[3]}점 · 사망 {f[4]}회{(me ? "   ← 나" : "")}\n");
            }

            _resultText.text     = sb.ToString();
            _resultRankText.text = "순위 계산 중...";
            _resultPanel.SetActive(true);
            _chatInput.gameObject.SetActive(false);

            AddChat($"── 클리어! 팀 {score}점 ──");
        }

        /// <summary>DB 저장이 끝난 뒤에 오는 순위 (서버 저장 큐가 보냄 · 8 · 9주차)</summary>
        private void OnClearRank(string json)
        {
            int rank  = JsonUtilityWrapper.GetInt(json, "Rank");
            int total = JsonUtilityWrapper.GetInt(json, "Total");

            _resultRankText.text = rank > 0
                ? $"이번 기록 : 스테이지 {rank}위 / {total}팀"
                : "순위 없음 (서버가 DB 없이 실행 중)";
        }

        private void OnPartnerLeft(string json)
        {
            ClearBoard();
            ShowLobby(JsonUtilityWrapper.GetString(json, "Message"));
            _lobbyMessage.color = GameConfig.ColorBad;
        }

        /// <summary>랭킹 TOP 10 — Board "순위,닉1,닉2,팀점수,클리어ms,시도|..." (10주차 Redis)</summary>
        private void OnRanking(string json)
        {
            int    stageId = JsonUtilityWrapper.GetInt(json, "StageId");
            string source  = JsonUtilityWrapper.GetString(json, "Source");

            var sb = new System.Text.StringBuilder();
            sb.Append($"{StageName(stageId)} 랭킹 TOP 10   <size=16>({source})</size>\n\n");

            int shown = 0;
            foreach (string[] f in Rows.Split(JsonUtilityWrapper.GetString(json, "Board")))
            {
                if (f.Length < 6) continue;
                bool mine = f[1] == _nickname || f[2] == _nickname;
                string line = $"{f[0],2}위  {f[1]} · {f[2]}   {f[3]}점  {Rows.Int(f, 4) / 1000f:0.0}초  {f[5]}회";
                sb.Append(mine ? $"<color=#7CE6A0>{line}</color>\n" : line + "\n");
                shown++;
            }
            if (shown == 0) sb.Append("아직 클리어 기록이 없습니다.");

            _rankingText.text = sb.ToString();
        }

        // ═══════════════════════════════════════
        // 클라 → 서버 (TCP)
        // ═══════════════════════════════════════
        private void RequestMatch(int stageId)
        {
            if (_network == null) return;

            _selectedStage = stageId;
            _ = _network.SendAsync(new { Type = 10, StageId = stageId });   // MATCH_REQ

            ShowLobby($"{StageName(stageId)} — 같이 할 사람을 찾는 중...\n(ESC : 취소)");
            _phase = Phase.Waiting;
            _lobbyMessage.color = GameConfig.ColorCoin;
            RequestRanking(stageId);
        }

        private void CancelMatch()
        {
            _ = _network?.SendAsync(new { Type = 15 });   // MATCH_CANCEL
            ShowLobby("매칭을 취소했습니다.");
        }

        /// <summary>게임 중 ESC — 서버는 판을 ABANDON 으로 끝내고 상대에게 PARTNER_LEFT 를 보냅니다</summary>
        private void LeaveGame()
        {
            _ = _network?.SendAsync(new { Type = 15 });   // MATCH_CANCEL (게임 중이면 나가기)
            ClearBoard();
            ShowLobby("게임에서 나왔습니다.");
        }

        private void RequestRanking(int stageId)
        {
            _selectedStage = stageId;
            _ = _network?.SendAsync(new { Type = 30, StageId = stageId });   // RANKING_REQ
        }

        private void SendChat(string text)
        {
            text = text.Trim();
            if (text.Length == 0 || _network == null) return;
            _ = _network.SendAsync(new { Type = 5, Message = text });   // CHAT (같은 방에만 감)
        }

        // ═══════════════════════════════════════
        // 이동 · 예측 (6주차)
        // ═══════════════════════════════════════
        private void HandleMove()
        {
            _moveTimer -= Time.deltaTime;
            if (_moveTimer > 0f) return;
            if (_me == null || _udp == null || !_udp.IsRunning) return;

            // 서버 좌표는 y 가 아래로 커집니다. 그래서 위쪽 키가 dy = -1 입니다.
            int dx = 0, dy = 0;
            char dir;
            if      (Input.GetKey(KeyCode.UpArrow)    || Input.GetKey(KeyCode.W)) { dy = -1; dir = 'W'; }
            else if (Input.GetKey(KeyCode.DownArrow)  || Input.GetKey(KeyCode.S)) { dy =  1; dir = 'S'; }
            else if (Input.GetKey(KeyCode.LeftArrow)  || Input.GetKey(KeyCode.A)) { dx = -1; dir = 'A'; }
            else if (Input.GetKey(KeyCode.RightArrow) || Input.GetKey(KeyCode.D)) { dx =  1; dir = 'D'; }
            else return;

            _moveTimer = GameConfig.MOVE_COOLDOWN;

            // 종점에 도착하면 서버가 입력을 무시합니다. 보내 봐야 소용없습니다.
            if (_me.Arrived) return;

            // ── 1. 보내고 번호를 받아둡니다 ──
            int seq = _udp.SendMove(dir);
            if (seq == 0) return;

            // ── 2. 아직 확인 안 된 입력으로 적어둡니다 ──
            _pendingInputs.Add(new PendingInput { Seq = seq, Dx = dx, Dy = dy });

            // ── 3. 예측 : 서버를 기다리지 않고 화면을 먼저 움직입니다 ──
            if (_predictOn)
            {
                StepGrid(_me, dx, dy);
                DrawLocalPlayer();
            }
        }

        /// <summary>
        /// 서버 Room.MovePlayer 와 같은 계산
        ///
        ///   서버 : if (p.Arrived) return;  if (Stage.IsWall(nx, ny)) return;  p.X = nx; p.Y = ny;
        ///   클라 : 아래
        ///
        /// 종점 칸에 들어서면 서버가 그 틱에 "도착" 으로 바꾸고 더는 안 움직이게 하므로
        /// 예측도 종점 칸에서는 멈춥니다.
        /// </summary>
        private void StepGrid(MazePlayer p, int dx, int dy)
        {
            if (p.Arrived || _map == null) return;
            if (_map.IsGoal(p.X, p.Y)) return;

            int nx = p.X + dx;
            int ny = p.Y + dy;
            if (_map.IsWall(nx, ny)) return;

            p.X = nx;
            p.Y = ny;
        }

        private void DrawLocalPlayer()
        {
            if (_me == null || _me.Body == null) return;
            _me.Body.transform.position = _map.ToWorld(_me.X, _me.Y);
        }

        /// <summary>STATE 가 올 때까지 0.3초마다 HELLO (UDP 는 잃어버릴 수 있으니 한 번으로는 부족)</summary>
        private void SendHelloUntilState()
        {
            if (_gotState || _udp == null) return;

            _helloTimer -= Time.deltaTime;
            if (_helloTimer > 0f) return;

            _udp.SendHello();
            _helloTimer = 0.3f;
        }

        /// <summary>서버가 보낸 위치 반영 — 나는 보정, 상대는 보간 목표만 바꿈</summary>
        private void ProcessState()
        {
            if (_udp == null) return;
            if (!_udp.TryGetLatestState(out List<StateRow> rows, out int ackSeq)) return;

            _gotState = true;
            _lastAck  = ackSeq;

            foreach (StateRow r in rows)
            {
                if (!_players.TryGetValue(r.PlayerId, out MazePlayer p)) continue;

                if (p.Arrived != r.Arrived)
                {
                    p.Arrived = r.Arrived;
                    SetArrivedLook(p);
                }

                if (p.IsLocal) ReconcileLocal(r.X, r.Y, ackSeq);
                else
                {
                    p.X = r.X;
                    p.Y = r.Y;
                    p.Target = _map.ToWorld(r.X, r.Y);
                }
            }
        }

        // ─────────────────────────────────────────
        // 보정 (Server Reconciliation) — v5 와 같은 세 단계
        //   1. 서버가 처리했다는 입력은 지운다
        //   2. 서버 좌표에서 출발한다              ← 서버가 진실
        //   3. 아직 확인 안 된 입력을 다시 적용한다
        // ─────────────────────────────────────────
        private void ReconcileLocal(int serverX, int serverY, int ackSeq)
        {
            _pendingInputs.RemoveAll(i => i.Seq <= ackSeq);

            if (!_predictOn)
            {
                _me.X = serverX;
                _me.Y = serverY;
                DrawLocalPlayer();
                return;
            }

            int beforeX = _me.X;
            int beforeY = _me.Y;

            _me.X = serverX;
            _me.Y = serverY;

            for (int i = 0; i < _pendingInputs.Count; i++)
                StepGrid(_me, _pendingInputs[i].Dx, _pendingInputs[i].Dy);

            if (_me.X != beforeX || _me.Y != beforeY) _corrections++;

            DrawLocalPlayer();
        }

        private void ProcessMovers()
        {
            if (_udp == null) return;
            if (!_udp.TryGetLatestMovers(out List<Vector2Int> list)) return;

            for (int i = 0; i < list.Count && i < _moverTargets.Count; i++)
                _moverTargets[i] = _map.ToWorld(list[i].x, list[i].y);
        }

        /// <summary>
        /// 보간 (5주차) — 상대와 움직이는 장애물은 목표 위치로 조금씩 갑니다
        /// 서버는 초당 30번만 보내니 받은 좌표로 바로 옮기면 뚝뚝 끊겨 보입니다.
        /// </summary>
        private void Interpolate()
        {
            foreach (MazePlayer p in _players.Values)
            {
                if (p.IsLocal || p.Body == null) continue;
                p.Body.transform.position = Vector3.Lerp(p.Body.transform.position, p.Target, Time.deltaTime * 14f);
            }

            for (int i = 0; i < _movers.Count; i++)
                if (_movers[i] != null)
                    _movers[i].transform.position = Vector3.Lerp(_movers[i].transform.position, _moverTargets[i], Time.deltaTime * 14f);

            foreach (MazePlayer p in _players.Values)
                if (p.Label != null && p.Body != null)
                    p.Label.transform.position = p.Body.transform.position + Vector3.up * 0.62f;
        }

        // ═══════════════════════════════════════
        // 미로 그리기
        // ═══════════════════════════════════════
        private void BuildBoard()
        {
            ClearBoard();

            _boardRoot = new GameObject("Board").transform;
            SetupCamera(_map.Width, _map.Height);

            for (int y = 0; y < _map.Height; y++)
            {
                for (int x = 0; x < _map.Width; x++)
                {
                    Vector3 pos = _map.ToWorld(x, y);
                    char c = _map.At(x, y);

                    if (c == '#')
                    {
                        SpriteFactory.CreateSpriteObject($"Wall_{x}_{y}", SpriteFactory.Square,
                            GameConfig.ColorWall, pos, 1f, -4, _boardRoot);
                        continue;
                    }

                    SpriteFactory.CreateSpriteObject($"Floor_{x}_{y}", SpriteFactory.Square,
                        c == 'G' ? GameConfig.ColorGoal : GameConfig.ColorFloor, pos, 0.94f, -5, _boardRoot);

                    if (c == 'X')
                    {
                        // 장애물 : 빨간 마름모 (닿으면 둘 다 처음부터)
                        GameObject spike = SpriteFactory.CreateSpriteObject($"Obstacle_{x}_{y}", SpriteFactory.Square,
                            GameConfig.ColorObstacle, pos, 0.55f, 2, _boardRoot);
                        spike.transform.rotation = Quaternion.Euler(0, 0, 45f);
                    }
                }
            }
        }

        private void SpawnPlayers(string players)
        {
            foreach (MazePlayer p in _players.Values)
            {
                if (p.Body  != null) Destroy(p.Body);
                if (p.Label != null) Destroy(p.Label);
            }
            _players.Clear();
            _me = null;

            // "id,닉네임,x,y|..."
            foreach (string[] f in Rows.Split(players))
            {
                if (f.Length < 4) continue;

                var p = new MazePlayer
                {
                    Id       = Rows.Int(f, 0),
                    Nickname = f[1],
                    X        = Rows.Int(f, 2),
                    Y        = Rows.Int(f, 3),
                };
                p.IsLocal = p.Id == _myPlayerId;
                p.Target  = _map.ToWorld(p.X, p.Y);

                Color color = p.IsLocal ? GameConfig.ColorMe : GameConfig.ColorPartner;
                p.Body = SpriteFactory.CreateSpriteObject($"Player_{p.Id}", SpriteFactory.Circle,
                    color, p.Target, 0.72f, p.IsLocal ? 11 : 10, _boardRoot);

                p.Label = new GameObject($"Label_{p.Id}");
                p.Label.transform.SetParent(_boardRoot, false);
                p.Label.transform.position = p.Target + Vector3.up * 0.62f;
                TextMesh tm = p.Label.AddComponent<TextMesh>();
                tm.text          = p.IsLocal ? p.Nickname + " (나)" : p.Nickname;
                tm.fontSize      = 48;
                tm.characterSize = 0.07f;
                tm.anchor        = TextAnchor.MiddleCenter;
                tm.color         = color;
                MeshRenderer mr = p.Label.GetComponent<MeshRenderer>();
                if (mr != null) mr.sortingOrder = 20;

                _players[p.Id] = p;
                if (p.IsLocal) _me = p;
            }
        }

        /// <summary>"x,y,종류|..." — 종류 1 코인 · 2 큰 코인</summary>
        private void SpawnCoins(string coins)
        {
            foreach (GameObject go in _coins.Values) if (go != null) Destroy(go);
            _coins.Clear();

            foreach (string[] f in Rows.Split(coins))
            {
                if (f.Length < 2) continue;
                var key = new Vector2Int(Rows.Int(f, 0), Rows.Int(f, 1));
                bool big = Rows.Int(f, 2) == 2;

                _coins[key] = SpriteFactory.CreateSpriteObject($"Coin_{key.x}_{key.y}", SpriteFactory.Circle,
                    big ? GameConfig.ColorBigCoin : GameConfig.ColorCoin,
                    _map.ToWorld(key.x, key.y), big ? 0.5f : 0.34f, 3, _boardRoot);
            }
        }

        /// <summary>"x,y|x,y" — 움직이는 장애물 처음 위치</summary>
        private void SpawnMovers(string movers)
        {
            _movers.Clear();
            _moverTargets.Clear();

            foreach (string[] f in Rows.Split(movers))
            {
                if (f.Length < 2) continue;
                Vector3 pos = _map.ToWorld(Rows.Int(f, 0), Rows.Int(f, 1));
                _movers.Add(SpriteFactory.CreateSpriteObject($"Mover_{_movers.Count}", SpriteFactory.Circle,
                    GameConfig.ColorMover, pos, 0.66f, 6, _boardRoot));
                _moverTargets.Add(pos);
            }
        }

        private void SetArrivedLook(MazePlayer p)
        {
            if (p.Body == null) return;
            SpriteRenderer sr = p.Body.GetComponent<SpriteRenderer>();
            Color baseColor = p.IsLocal ? GameConfig.ColorMe : GameConfig.ColorPartner;
            sr.color = p.Arrived ? Color.Lerp(baseColor, Color.white, 0.55f) : baseColor;
        }

        private void ClearBoard()
        {
            if (_boardRoot != null) Destroy(_boardRoot.gameObject);
            _boardRoot = null;
            _players.Clear();
            _coins.Clear();
            _movers.Clear();
            _moverTargets.Clear();
            _me = null;
            _pendingInputs.Clear();
            if (_chatInput != null) _chatInput.gameObject.SetActive(false);
        }

        private MazePlayer Partner()
        {
            foreach (MazePlayer p in _players.Values) if (!p.IsLocal) return p;
            return null;
        }

        private string StageName(int id)
        {
            int i = _stageIds.IndexOf(id);
            return i >= 0 ? $"{id}. {_stageNames[i]}" : $"스테이지 {id}";
        }

        // ═══════════════════════════════════════
        // 카메라 — 맵 크기에 맞춰 줌
        // ═══════════════════════════════════════
        private void SetupCamera(int width, int height)
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                GameObject camObj = new GameObject("Main Camera");
                camObj.tag = "MainCamera";
                cam = camObj.AddComponent<Camera>();
            }

            // 위아래 UI 자리(약 12%)를 남기고 맵 전체가 보이게
            float byHeight = height * 0.5f + 0.8f;
            float byWidth  = (width * 0.5f + 0.8f) / Mathf.Max(0.5f, cam.aspect);
            cam.orthographic     = true;
            cam.orthographicSize = Mathf.Max(byHeight, byWidth) * 1.28f;
            cam.transform.position = new Vector3(0, -0.2f, -10);
            cam.backgroundColor  = GameConfig.ColorBackground;
            cam.clearFlags       = CameraClearFlags.SolidColor;
        }

        // ═══════════════════════════════════════
        // UI
        // ═══════════════════════════════════════
        private void BuildUI()
        {
            UIBuilder.EnsureEventSystem();

            Canvas canvas = UIBuilder.CreateCanvas("GameCanvas");
            Transform root = canvas.transform;

            Vector2 TL = new Vector2(0, 1), TC = new Vector2(0.5f, 1), TR = new Vector2(1, 1);
            Vector2 BL = Vector2.zero, BC = new Vector2(0.5f, 0), C = new Vector2(0.5f, 0.5f);

            // ── 상단 바 ──
            UIBuilder.CreatePanel(root, "TopBar", new Color(0.11f, 0.14f, 0.28f, 0.95f),
                TL, TR, TC, Vector2.zero, new Vector2(0, 64));

            _stageText = UIBuilder.CreateText(root, "StageText", "협동 미로 탈출", 26, Color.white,
                TL, TL, TL, new Vector2(24, -16), new Vector2(420, 36), TextAnchor.MiddleLeft, FontStyle.Bold);
            _scoreText = UIBuilder.CreateText(root, "ScoreText", "", 26, GameConfig.ColorCoin,
                TC, TC, TC, new Vector2(-90, -16), new Vector2(300, 36), TextAnchor.MiddleCenter, FontStyle.Bold);
            _timeText = UIBuilder.CreateText(root, "TimeText", "", 26, Color.white,
                TC, TC, TC, new Vector2(140, -16), new Vector2(160, 36), TextAnchor.MiddleCenter, FontStyle.Bold);
            _statusText = UIBuilder.CreateText(root, "StatusText", "● 서버 미연결", 20, GameConfig.ColorBad,
                TR, TR, TR, new Vector2(-24, -18), new Vector2(380, 32), TextAnchor.MiddleRight);

            // 가운데 위 알림 (장애물에 닿았을 때 등)
            _bannerText = UIBuilder.CreateText(root, "Banner", "", 26, Color.white,
                TC, TC, TC, new Vector2(0, -80), new Vector2(1000, 40), TextAnchor.MiddleCenter, FontStyle.Bold);

            // ── 아래 ──
            _chatLogText = UIBuilder.CreateText(root, "ChatLog", "", 18, new Color(0.75f, 0.80f, 0.92f),
                BL, BL, BL, new Vector2(24, 96), new Vector2(640, 130), TextAnchor.LowerLeft);
            _predictText = UIBuilder.CreateText(root, "PredictText", "", 18, new Color(0.55f, 0.85f, 0.98f),
                BL, BL, BL, new Vector2(24, 54), new Vector2(640, 30), TextAnchor.MiddleLeft);
            _helpText = UIBuilder.CreateText(root, "HelpText", "", 18, GameConfig.ColorDim,
                BC, BC, BC, new Vector2(0, 14), new Vector2(1200, 30), TextAnchor.MiddleCenter);

            _chatInput = UIBuilder.CreateInputField(root, "ChatInput", "채팅 입력 후 Enter (같은 방 사람에게만)",
                BL, new Vector2(344, 250), new Vector2(640, 40), 60, 20);
            _chatInput.onEndEdit.AddListener(text =>
            {
                if (Input.GetKey(KeyCode.Return) || Input.GetKey(KeyCode.KeypadEnter)) SendChat(text);
                _chatInput.text = "";
                _chatInput.gameObject.SetActive(false);
            });
            _chatInput.gameObject.SetActive(false);

            // ── 처음 화면 : 닉네임 ──
            _titlePanel = UIBuilder.CreatePanel(root, "TitlePanel", new Color(0.05f, 0.06f, 0.14f, 0.95f),
                C, C, C, Vector2.zero, new Vector2(640, 360)).gameObject;
            Transform t = _titlePanel.transform;
            UIBuilder.CreateText(t, "Title", "협동 미로 탈출", 44, Color.white,
                C, C, C, new Vector2(0, 120), new Vector2(600, 60), TextAnchor.MiddleCenter, FontStyle.Bold);
            UIBuilder.CreateText(t, "Sub", "둘이 함께 장애물을 피해 종점까지!", 20, GameConfig.ColorDim,
                C, C, C, new Vector2(0, 76), new Vector2(600, 30), TextAnchor.MiddleCenter);
            _nickInput = UIBuilder.CreateInputField(t, "NickInput", "닉네임 (2~12자)",
                C, new Vector2(-70, 10), new Vector2(360, 52), GameConfig.NICK_MAX, 26);
            _nickInput.text = DefaultNickname();
            UIBuilder.CreateButton(t, "ConnectButton", "접속", C, new Vector2(185, 10), new Vector2(130, 52),
                GameConfig.ColorGood, Connect, 24);
            _titleMessage = UIBuilder.CreateText(t, "TitleMessage", "", 20, GameConfig.ColorDim,
                C, C, C, new Vector2(0, -70), new Vector2(600, 60), TextAnchor.MiddleCenter);
            _titleMessage.horizontalOverflow = HorizontalWrapMode.Wrap;

            // ── 로비 : 스테이지 고르기 + 랭킹 ──
            _lobbyPanel = UIBuilder.CreatePanel(root, "LobbyPanel", new Color(0.05f, 0.06f, 0.14f, 0.95f),
                C, C, C, Vector2.zero, new Vector2(1060, 500)).gameObject;
            Transform l = _lobbyPanel.transform;
            UIBuilder.CreateText(l, "LobbyTitle", "스테이지 선택", 32, Color.white,
                C, C, C, new Vector2(-270, 200), new Vector2(460, 44), TextAnchor.MiddleLeft, FontStyle.Bold);
            _stageListRoot = new GameObject("StageList", typeof(RectTransform)).transform;
            _stageListRoot.SetParent(l, false);
            _lobbyMessage = UIBuilder.CreateText(l, "LobbyMessage", "", 20, GameConfig.ColorDim,
                C, C, C, new Vector2(-270, -190), new Vector2(480, 70), TextAnchor.MiddleLeft);
            _lobbyMessage.horizontalOverflow = HorizontalWrapMode.Wrap;
            UIBuilder.CreatePanel(l, "Divider", new Color(0.2f, 0.24f, 0.4f), C, C, C,
                new Vector2(20, 0), new Vector2(2, 440));
            _rankingText = UIBuilder.CreateText(l, "RankingText", "랭킹 버튼을 누르면 TOP 10 이 나옵니다.", 19,
                new Color(0.85f, 0.88f, 0.96f), C, C, C, new Vector2(275, 0), new Vector2(470, 440),
                TextAnchor.UpperLeft);
            _lobbyPanel.SetActive(false);

            // ── 결과 ──
            _resultPanel = UIBuilder.CreatePanel(root, "ResultPanel", new Color(0.05f, 0.06f, 0.14f, 0.94f),
                C, C, C, Vector2.zero, new Vector2(640, 420)).gameObject;
            Transform r = _resultPanel.transform;
            _resultText = UIBuilder.CreateText(r, "ResultText", "", 24, Color.white,
                C, C, C, new Vector2(0, 50), new Vector2(600, 280), TextAnchor.MiddleCenter, FontStyle.Bold);
            _resultRankText = UIBuilder.CreateText(r, "ResultRank", "", 24, GameConfig.ColorCoin,
                C, C, C, new Vector2(0, -120), new Vector2(600, 36), TextAnchor.MiddleCenter, FontStyle.Bold);
            UIBuilder.CreateText(r, "ResultHint", "Enter : 로비   ·   R : 같은 스테이지 다시   ·   L : 랭킹", 18,
                GameConfig.ColorDim, C, C, C, new Vector2(0, -175), new Vector2(600, 30), TextAnchor.MiddleCenter);
            _resultPanel.SetActive(false);
        }

        /// <summary>서버가 알려준 스테이지 수만큼 [매칭] [랭킹] 버튼 줄을 만듭니다</summary>
        private void BuildStageButtons()
        {
            for (int i = _stageListRoot.childCount - 1; i >= 0; i--)
                Destroy(_stageListRoot.GetChild(i).gameObject);

            Vector2 C = new Vector2(0.5f, 0.5f);
            for (int i = 0; i < _stageIds.Count && i < 6; i++)
            {
                int id = _stageIds[i];
                float y = 130 - i * 62;

                UIBuilder.CreateText(_stageListRoot, $"StageName_{id}", $"{i + 1}.  {_stageNames[i]}", 24, Color.white,
                    C, C, C, new Vector2(-330, y), new Vector2(300, 44), TextAnchor.MiddleLeft, FontStyle.Bold);
                UIBuilder.CreateButton(_stageListRoot, $"Match_{id}", "매칭", C, new Vector2(-110, y), new Vector2(110, 46),
                    GameConfig.ColorGood, () => RequestMatch(id));
                UIBuilder.CreateButton(_stageListRoot, $"Rank_{id}", "랭킹", C, new Vector2(10, y), new Vector2(110, 46),
                    new Color(0.31f, 0.45f, 0.75f), () => RequestRanking(id));
            }
        }

        private void ShowTitle(string message)
        {
            _phase = Phase.Title;
            _titlePanel.SetActive(true);
            _lobbyPanel.SetActive(false);
            _resultPanel.SetActive(false);
            _titleMessage.text  = message;
            _titleMessage.color = GameConfig.ColorDim;
            _stageText.text = "협동 미로 탈출";
            _scoreText.text = "";
            _timeText.text  = "";
            _helpText.text  = "Enter 접속   ·   ESC 종료";
            _nickInput.ActivateInputField();
        }

        private void ShowLobby(string message)
        {
            ClearBoard();
            _phase = Phase.Lobby;
            _titlePanel.SetActive(false);
            _resultPanel.SetActive(false);
            _lobbyPanel.SetActive(true);
            _lobbyMessage.text  = message;
            _lobbyMessage.color = GameConfig.ColorDim;
            _stageText.text = "로비";
            _scoreText.text = "";
            _timeText.text  = "";
            _helpText.text  = "숫자키 / 매칭 버튼 : 스테이지 고르기   ·   L 랭킹   ·   ESC 종료";
        }

        private void UpdateHud()
        {
            _stageText.text = $"{_stageName}  ·  {_attempt}번째 시도";
            _scoreText.text = $"팀 점수 {_teamScore}  ·  코인 {_coins.Count}개 남음";
            _helpText.text  = "방향키 / WASD 이동   ·   T 채팅   ·   P 예측 끄기/켜기   ·   ESC 나가기";
        }

        private void SetStatus(string text, Color color)
        {
            _statusText.text  = text;
            _statusText.color = color;
        }

        private void AddChat(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            _chatLines.Add(line);
            if (_chatLines.Count > 5) _chatLines.RemoveAt(0);
            _chatLogText.text = string.Join("\n", _chatLines);
        }

        private void ShowBanner(string text, Color color)
        {
            _bannerText.text  = text;
            _bannerText.color = color;
            _bannerTimer      = 2.5f;
        }

        private void UpdateBanner()
        {
            if (_bannerTimer <= 0f) return;
            _bannerTimer -= Time.deltaTime;
            if (_bannerTimer <= 0f) _bannerText.text = "";
        }

        /// <summary>예측 상태 (v5 와 같음) — 보정 횟수가 0 근처면 예측이 서버와 잘 맞는 것</summary>
        private void UpdatePredictText()
        {
            if (_phase != Phase.Playing) { _predictText.text = ""; return; }

            if (_predictOn)
            {
                _predictText.text  = $"예측 ON    확인 안 됨 {_pendingInputs.Count}    보정 {_corrections}회    서버 확인 번호 {_lastAck}";
                _predictText.color = new Color(0.55f, 0.85f, 0.98f);
            }
            else
            {
                _predictText.text  = "예측 OFF   (서버 답을 기다립니다 — 조작이 무거워집니다)";
                _predictText.color = new Color(0.98f, 0.62f, 0.14f);
            }
        }
    }
}
