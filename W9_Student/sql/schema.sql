-- ════════════════════════════════════════════════════════════
--  협동 미로 탈출 — DB 만들기 (기말 프로젝트 · TICKET-100)
--
--  MySQL Workbench 에서 root 로 접속한 뒤, 이 파일을 처음부터 끝까지 실행하세요.
--  몇 번을 다시 실행해도 처음 상태로 돌아갑니다. (판 기록이 지워집니다)
--
--  만드는 것
--    1. 데이터베이스 coopmaze
--    2. 테이블 6개 + 뷰 1개 (DB설계/README.md 7장)
--         players        접속 기록 (닉네임은 이번 접속에만 씀)
--         stages         맵 (서버가 시작할 때 읽어서 메모리에 둠)
--         item_types     코인 종류 · 점수
--         matches        한 판 (PLAYING → CLEAR / ABANDON)
--         match_results  한 판의 사람별 기록
--         item_pickups   코인 획득 기록 (실패한 시도 포함, 치트 조사용)
--         v_rankings     (뷰) 클리어한 판 순위표
--    3. 게임 서버 전용 계정 maze_server   ← root 를 쓰지 않습니다 (8주차와 같은 이유)
-- ════════════════════════════════════════════════════════════

DROP DATABASE IF EXISTS coopmaze;
CREATE DATABASE coopmaze DEFAULT CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci;
USE coopmaze;


-- ── 1. 접속 기록 ────────────────────────────────────────────
--   left_at 이 NULL 이면 지금 접속 중.
--   닉네임 중복은 "지금 접속 중인 사람끼리" 만 막아서(서버 메모리) UNIQUE 가 아닙니다.
CREATE TABLE players (
    id         INT          AUTO_INCREMENT PRIMARY KEY,
    nickname   VARCHAR(12)  NOT NULL,
    ip         VARCHAR(45)  NOT NULL DEFAULT '',
    joined_at  DATETIME     NOT NULL DEFAULT CURRENT_TIMESTAMP,
    left_at    DATETIME     NULL,
    INDEX idx_nickname (nickname),
    INDEX idx_online (left_at)
);


-- ── 2. 스테이지 ─────────────────────────────────────────────
--   map_data : 한 줄에 한 행인 문자열 배열 (JSON)
--     #  벽      .  빈칸      X  장애물(닿으면 사망)
--     C  코인    B  큰 코인   G  종점      S  출발점 후보
--     >  가로로 왕복하는 장애물    v  세로로 왕복하는 장애물
CREATE TABLE stages (
    id            INT          PRIMARY KEY,
    name          VARCHAR(30)  NOT NULL,
    width         INT          NOT NULL,
    height        INT          NOT NULL,
    map_data      JSON         NOT NULL,
    spawn_points  JSON         NOT NULL,
    total_coins   INT          NOT NULL
);


-- ── 3. 아이템 종류 ──────────────────────────────────────────
CREATE TABLE item_types (
    id     INT          PRIMARY KEY,
    code   VARCHAR(20)  NOT NULL UNIQUE,
    name   VARCHAR(20)  NOT NULL,
    score  INT          NOT NULL
);


-- ── 4. 한 판 ────────────────────────────────────────────────
--   게임이 시작될 때 PLAYING 으로 만들고, 끝나면 CLEAR / ABANDON 으로 고칩니다.
--   서버가 죽었다 켜지면 남아 있는 PLAYING 을 ABANDON 으로 정리합니다.
CREATE TABLE matches (
    id             BIGINT       AUTO_INCREMENT PRIMARY KEY,
    stage_id       INT          NOT NULL,
    room_code      CHAR(6)      NOT NULL,
    status         ENUM('PLAYING', 'CLEAR', 'ABANDON') NOT NULL DEFAULT 'PLAYING',
    attempt_count  INT          NOT NULL DEFAULT 1,
    started_at     DATETIME(3)  NOT NULL,
    ended_at       DATETIME(3)  NULL,
    clear_time_ms  INT          NULL,
    team_score     INT          NOT NULL DEFAULT 0,
    FOREIGN KEY (stage_id) REFERENCES stages(id),
    -- 랭킹 쿼리 (스테이지별 · 클리어만 · 점수 ↓ 시간 ↑ 시도 ↑) 전용 인덱스
    INDEX idx_rank (stage_id, status, team_score DESC, clear_time_ms, attempt_count)
);


-- ── 5. 판의 사람별 기록 ─────────────────────────────────────
CREATE TABLE match_results (
    match_id         BIGINT  NOT NULL,
    player_id        INT     NOT NULL,
    coins_collected  INT     NOT NULL DEFAULT 0,
    deaths_count     INT     NOT NULL DEFAULT 0,
    score            INT     NOT NULL DEFAULT 0,
    PRIMARY KEY (match_id, player_id),
    FOREIGN KEY (match_id)  REFERENCES matches(id),
    FOREIGN KEY (player_id) REFERENCES players(id)
);


-- ── 6. 코인 획득 기록 ───────────────────────────────────────
CREATE TABLE item_pickups (
    id            BIGINT       AUTO_INCREMENT PRIMARY KEY,
    match_id      BIGINT       NOT NULL,
    player_id     INT          NOT NULL,
    item_type_id  INT          NOT NULL,
    attempt_no    INT          NOT NULL,
    pos_x         INT          NOT NULL,
    pos_y         INT          NOT NULL,
    picked_at     DATETIME(3)  NOT NULL,
    FOREIGN KEY (match_id, player_id) REFERENCES match_results(match_id, player_id),
    FOREIGN KEY (item_type_id)        REFERENCES item_types(id)
);


-- ── 7. 랭킹 뷰 ──────────────────────────────────────────────
--   클리어한 판만, 두 사람 닉네임을 한 줄로.
--   정렬은 쓰는 쪽에서 : ORDER BY team_score DESC, clear_time_ms, attempt_count
CREATE VIEW v_rankings AS
SELECT  m.stage_id,
        m.id              AS match_id,
        MIN(p.nickname)   AS nick1,
        MAX(p.nickname)   AS nick2,
        m.team_score,
        m.clear_time_ms,
        m.attempt_count,
        m.ended_at
FROM    matches m
JOIN    match_results r ON r.match_id = m.id
JOIN    players p       ON p.id = r.player_id
WHERE   m.status = 'CLEAR'
GROUP BY m.id;


-- ── 8. 기획 데이터 ──────────────────────────────────────────
INSERT INTO item_types (id, code, name, score) VALUES
    (1, 'COIN',     '코인',    10),
    (2, 'BIG_COIN', '큰 코인', 50);

INSERT INTO stages (id, name, width, height, map_data, spawn_points, total_coins) VALUES
(1, 'ù ����', 15, 9,
'[
  "###############",
  "#S....C...X..S#",
  "#.###.###.###.#",
  "#.#C....#...#.#",
  "#...###.#.#.#.#",
  "###.....X.#C..#",
  "#S..#.###.###.#",
  "#.C.#...B....G#",
  "###############"
]',
'[[1, 1], [13, 1], [1, 6]]', 5),
(2, '�����̴� ��', 19, 11,
'[
  "###################",
  "#S.....C.....C...S#",
  "#.#####.#####.###.#",
  "#.>.......C.......#",
  "#.###.#######.###.#",
  "#C..#....B....#..C#",
  "#.#.#.###.###.#.#.#",
  "#.#.....>.......#.#",
  "#.#####.##.##.###.#",
  "#S.....X..G..X...S#",
  "###################"
]',
'[[1, 1], [17, 1], [1, 9], [17, 9]]', 6),
(3, '������', 23, 13,
'[
  "#######################",
  "#S.......#C......#...S#",
  "#.#####.##.#####.#.##.#",
  "#.#C..#....#..v..#..#.#",
  "#.#.#.####.#.....##.#.#",
  "#...#..>.....#.B.#..#.#",
  "###.#######.##.###.##.#",
  "#C.....X....#........C#",
  "#.###.####.##.###.###.#",
  "#.#S..#.....>.....#...#",
  "#.#.###.###.#.###.#.#.#",
  "#S....X...#...#..G#S#.#",
  "#######################"
]',
'[[1, 1], [21, 1], [3, 9], [1, 11], [19, 11]]', 5);


-- ── 9. 게임 서버 전용 계정 ─────────────────────────────────
--   SELECT · INSERT · UPDATE 만 줍니다. DELETE · DROP 은 주지 않습니다.
--   → 서버 코드가 뚫려도 테이블을 지우거나 기록을 삭제할 수 없습니다.
--   (로컬 테스트 전용 비밀번호입니다. dbsettings.json 과 같아야 합니다)
DROP USER IF EXISTS 'maze_server'@'localhost';
CREATE USER 'maze_server'@'localhost' IDENTIFIED BY 'maze-server-2026';
GRANT SELECT, INSERT, UPDATE ON coopmaze.* TO 'maze_server'@'localhost';

-- 확인
SHOW GRANTS FOR 'maze_server'@'localhost';
SELECT id, name, width, height, total_coins FROM stages;
