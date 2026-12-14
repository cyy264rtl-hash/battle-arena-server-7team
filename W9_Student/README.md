# 협동 미로 탈출 (기말 대체 과제 · TICKET-100)

- 학번 · 이름 : 22220290 박근형 (7팀)
- GitHub : <https://github.com/cyy264rtl-hash/battle-arena-server-7team> (브랜치 `final/ticket-100`, 이 폴더 `W9_Student/`)
- 과목 : 게임 서버 프로그래밍 (2026 2학기)

학기 동안 만든 배틀아레나 서버(W9 실습 코드)를 처음부터 새로 짜지 않고, 우리 팀 기획인 **협동 미로 탈출**로 바꿨습니다.
기획은 11/06 에 2인용으로 다시 정리한 최종 기획 **[`기획/README.md`](기획/README.md)** 를 따랐고, 방 입장 코드 대신 **같은 스테이지를 고른 두 명을 서버가 자동으로 묶는** 방식으로 줄였습니다.

> 저장소 루트의 `README.md` · `erd_*.png` 는 9월부터 11월 초까지의 **예전 기획(2-4인, 협동 장치 · 시야 제한 · 공동 코인)** 입니다. 이번 과제는 그 기획을 2인 협동으로 줄인 `기획/README.md` (10/07 기획표 `게임서버프로그래밍 게임기획.png` 를 자세히 정리한 것) 기준입니다.

---

## 1. 게임 규칙

- 2명이 한 팀. 로비에서 스테이지를 고르면 같은 스테이지를 고른 사람과 방이 만들어집니다.
- 둘 다 랜덤한 출발점에서 시작해서 **둘 다 종점(초록 칸)에 도착하면 클리어**입니다.
- 미로에는 벽, 장애물(빨간 마름모), 움직이는 장애물(보라색 원), 코인(노랑 10점), 큰 코인(주황 50점)이 있습니다.
- **한 명이라도 장애물에 닿으면 둘 다 새 출발점에서 다시 시작**합니다. 코인도 다시 깔리고 팀 점수도 0 부터입니다.
- 종점에 먼저 도착한 사람은 거기서 멈추고 상대를 기다립니다.
- 랭킹은 스테이지별로 **팀 점수 → 클리어 시간 → 시도 횟수** 순서로 매깁니다.

스테이지 3개 : `1. 첫 걸음`(15x9) · `2. 움직이는 벽`(19x11) · `3. 갈림길`(23x13)

---

## 2. 폴더 구성

```
W9_Student/
├─ README.md               ← 이 파일
├─ prompts.md              ← AI 사용 기록
├─ BattleArena.sln         ← 서버 · 테스트 봇 솔루션
├─ BattleArenaServer/      ← 게임 서버 (.NET 8 콘솔)
│   ├─ dbsettings.json         DB 주소 · 비밀번호 (압축 파일에만 있음, GitHub 에는 없음)
│   └─ dbsettings.sample.json  같은 내용의 견본
├─ BattleArenaClient_v5/   ← Unity 클라이언트 프로젝트 (Unity 6000.0.23f1)
├─ ClientBuild/            ← 클라이언트 실행 파일 CoopMazeEscape.exe (압축 파일에만 있음, GitHub 에는 없음)
├─ 기획/README.md          ← 최종 게임 기획 (규칙 · 화면 · 패킷 · DB · 예외 처리)
├─ TestClient/             ← 자동으로 미로를 푸는 봇 (서버 시험용)
└─ sql/schema.sql          ← MySQL 데이터베이스 · 테이블 · 계정 만들기
```

`SqlLab` · `RedisLab` · `CheatClient` · `Database/` 는 수업 실습 때 받은 그대로 남겨 둔 것이라 게임 실행에는 필요 없습니다.

---

## 3. 실행 순서

### 준비물

| 프로그램 | 주소 | 비고 |
|---|---|---|
| .NET 8 SDK | | 서버 · 봇 빌드 |
| MySQL 8 | localhost:3306 | 서비스로 켜져 있으면 됨 |
| Redis | 127.0.0.1:6379 | 수업 때 설치한 MSOpenTech Redis 3.0.504 |
| MongoDB Community | 127.0.0.1:27017 | "Install MongoD as a Service" 로 설치 |
| Unity 6000.0.23f1 | | 클라이언트 **프로젝트**를 열 때만. `ClientBuild/` 의 exe 로 실행하면 필요 없음 |

Redis 나 MongoDB 가 꺼져 있어도 서버는 뜹니다. 그때는 랭킹을 MySQL 에서 읽고, 판 로그만 남지 않습니다.

### ① DB 만들기 (처음 한 번)

MySQL Workbench 에 **root** 로 접속해서 `sql/schema.sql` 을 처음부터 끝까지 실행합니다.

- 데이터베이스 이름 : **`coopmaze`**
- 만들어지는 것 : 테이블 6개(`players` `stages` `item_types` `matches` `match_results` `item_pickups`) + 뷰 `v_rankings` + 스테이지 3개 · 코인 종류 2개
- 게임 서버 전용 계정 `maze_server` (SELECT · INSERT · UPDATE 만, 로컬 테스트 전용 비밀번호)

여러 번 실행해도 처음 상태로 돌아갑니다.

### ② 서버 실행

`BattleArenaServer/dbsettings.json` 은 압축 파일에 들어 있습니다. (GitHub 에서 받았다면 `dbsettings.sample.json` 을 복사해서 이름만 바꾸면 됩니다)

```
cd BattleArenaServer
dotnet run
```

또는 `BattleArena.sln` 을 열고 BattleArenaServer 를 시작 프로젝트로 실행합니다.
아래처럼 나오면 준비 끝입니다.

```
[DB] 연결 성공 — MySQL 8.0.x
[스테이지] DB 에서 3개를 읽었습니다
[Redis] 연결 성공 - 127.0.0.1:6379
[Mongo] 연결 성공 — coopmaze
[TCP] 포트 7777번에서 접속을 기다립니다...
[UDP] 포트 7778번에서 조작을 기다립니다
```

### ③ 클라이언트 2개 실행

- **exe (권장)** : `ClientBuild/CoopMazeEscape.exe` 를 **두 번** 실행합니다. Unity 가 없어도 됩니다. (창 모드라 나란히 놓고 할 수 있습니다)
  `-nick 홍길동` 을 붙이면 그 이름으로 바로 접속합니다.
- **Unity 프로젝트** : Unity Hub → Add → `BattleArenaClient_v5` 를 열고 Play. 다른 하나는 exe 로 띄웁니다. (첫 실행 때 Library 를 만드느라 몇 분 걸립니다)
- **혼자 시험할 때** : 클라 하나 + 아래 봇. 봇과 같은 스테이지를 고르면 같이 미로를 풉니다.

> `ClientBuild/` 의 exe 는 이 PC 에 설치된 Unity 6.7 (6000.7.0f1) 로 빌드했습니다. 프로젝트 파일은 6000.0.23f1 그대로입니다. (6.7 에서는 컴파일 오류 0개, 경고는 `FindFirstObjectByType` 이름이 바뀐다는 안내 2개)

각 창에서 닉네임을 넣고 접속 → **같은 스테이지**의 [매칭] 을 누르면 게임이 시작됩니다.

### (선택) 봇으로 시험

사람 대신 봇을 붙여 볼 수 있습니다. 봇끼리 같은 스테이지를 고르면 둘이 알아서 미로를 풉니다.

```
cd TestClient
dotnet run -- 봇A 2
dotnet run -- 봇B 2            (다른 창에서)
dotnet run -- 봇C 2 --speedhack   (빨리 보내기 : 서버가 막는지 확인)
```

### 조작

| 화면 | 키 |
|---|---|
| 처음 | 닉네임 입력 후 Enter |
| 로비 | 숫자키 / [매칭] 스테이지 고르기 · L 랭킹 · ESC 종료 |
| 기다리는 중 | ESC 취소 |
| 게임 | 방향키 / WASD 이동 · T 채팅 · P 예측 켜기/끄기 · ESC 나가기 |
| 결과 | Enter 로비 · R 같은 스테이지 다시 · L 랭킹 |

### 서버 콘솔 명령

| 명령 | 하는 일 |
|---|---|
| `rank 2` / `rankdb 2` | 2번 스테이지 TOP 10 (Redis / MySQL) — 둘이 같아야 정상 |
| `rebuild` | Redis 랭킹을 MySQL 에서 다시 채움 |
| `rooms` · `who` | 지금 열린 방 · 접속자 |
| `log 닉네임` | 그 사람의 최근 판 5개 (MongoDB) |
| `replay 판번호` | 그 판에서 일어난 일 (MongoDB) |

---

## 4. 수업 내용을 어디에 썼나

| No. | 수업 내용 | 파일 | 이 게임에서 |
|---|---|---|---|
| 1 | TCP · 길이 붙인 패킷 · async | `PacketHelper.cs` `ClientSession.cs` `GameServer.cs` / 클라 `NetworkClient.cs` | `[길이 4바이트][JSON]` 그대로. 닉네임 · 매칭 · 게임 시작 · 사망 · 클리어 · 랭킹 · 채팅처럼 놓치면 안 되는 것은 TCP. Accept · Receive 는 `async` (`PacketHelper.ReceiveAsync` 가 길이만큼 다 받을 때까지 반복해서 읽음) |
| 2 | UDP 위치 동기화 · 보간 | `UdpServer.cs` `Room.BroadcastStateAsync` / 클라 `UdpNetworkClient.cs` `GameManager.Interpolate` | 이동은 UDP. 클라는 `MOVE\|id\|seq\|W` 처럼 방향만 보내고, 서버는 초당 30번 `STATE\|틱\|AckSeq\|id,x,y,도착` 과 `MOVERS` 를 보냄. 상대 캐릭터와 움직이는 장애물은 Lerp 로 보간 |
| 3 | 서버 권위 · 틱 루프 · 치트 방어 · 클라 예측 | `GameLoop.cs` `Room.cs` / 클라 `GameManager.HandleMove · ReconcileLocal` | 판정(벽 · 장애물 · 코인 · 종점 · 클리어)은 전부 서버의 30fps 틱 안에서. 받은 쓰레드는 `ConcurrentQueue` 에 넣기만 하고 틱이 꺼내서 처리하므로 lock 이 없음. 방어 : 보낸 IP 확인, 지난 seq 버림, 대각선 · 두 칸 거부, 입력 버퍼 5개(넘치면 오래된 것 버림), 걸음 쿨타임 4틱. 클라는 6주차 방식 그대로 예측 → AckSeq 로 보정 (벽 검사도 같이 함) |
| 4 | MySQL · C# · 트랜잭션 · 저장 큐 | `Db/*.cs` `sql/schema.sql` | 판 시작 때 `matches` 에 PLAYING, 끝나면 트랜잭션 하나로 `matches` 갱신 + `match_results` + `item_pickups`. 저장은 `SaveQueue`(Channel) 가 따로 해서 틱이 DB 를 기다리지 않음. 실패하면 3번 다시 시도. 모든 SQL 은 `@` 매개변수. 서버가 죽었다 켜지면 끝나지 않은 판을 ABANDON 으로 정리 |
| 5 | Redis 랭킹(Sorted Set) · 캐시 | `Cache/RankingCache.cs` `Cache/RedisCache.cs` | 스테이지마다 `maze:rank:{스테이지}` Sorted Set. 점수 하나에 "팀 점수 → 시간 → 시도" 를 묶어 넣어 `ZREVRANGE` 한 번으로 TOP 10. 원본은 MySQL(`v_rankings`) 이고 Redis 가 비면 `rebuild` 로 다시 채움. Redis 가 꺼져 있으면 MySQL 에서 읽음 |
| 6 | MongoDB 판 로그 | `Mongo/MongoStore.cs` `Mongo/MatchLog.cs` `Mongo/MatchLogRepository.cs` | 판이 끝나면 MySQL 저장 뒤 같은 `match_id` 로 문서 하나를 `coopmaze.match_logs` 에 넣음. 사건(코인 · 사망 · 재시작 · 도착 · 클리어 · 이탈)마다 칸이 달라서 `[BsonIgnoreIfNull]`. `log` · `replay` 명령과 입장 인사의 "지난 판" 이 여기서 읽음 |

---

## 5. 저장하는 곳 정리

| DB | 이름 | 무엇 |
|---|---|---|
| MySQL | `coopmaze` | 원본. 접속 기록, 스테이지, 판 · 사람별 결과, 코인 획득 기록 |
| Redis | `maze:rank:{스테이지}` (Sorted Set), `maze:match:{판번호}` (String) | 랭킹 사본 (빠르게 읽기용) |
| MongoDB | `coopmaze` · `match_logs` | 판 하나 = 문서 하나. 판 안에서 일어난 일 (다시 보기 · 조사용) |

테이블 설계는 `기획/README.md` 7장, 테이블마다의 설명은 `sql/schema.sql` 의 주석에 있습니다.

---

## 6. 수업 코드에서 바꾼 것 · 직접 정한 것

- **방이 여러 개** : 배틀아레나는 서버 전체가 한 판이었는데, 미로 탈출은 두 명씩 따로 놀아서 `Room` 을 만들고 방마다 맵 · 코인 · 장애물 · 시도 횟수를 따로 둡니다. 방도 틱 안에서만 건드려서 lock 은 여전히 없습니다.
- **방 코드 대신 자동 매칭** : 기획서에는 6자리 방 코드로 친구를 부르는 기능이 있었는데, 시간 안에 끝내려고 "같은 스테이지 고른 두 명" 으로 줄였습니다. 방 코드는 내부 이름과 DB 기록에만 씁니다. 그래서 기획 6장의 패킷 10-14 (`ROOM_CREATE` 부터 `ROOM_JOIN_FAIL` 까지) 는 `MATCH_REQ(10)` · `MATCH_WAIT(11)` · `MATCH_CANCEL(15)` 로 바뀌었습니다.
- **기획에 없던 것 추가** : 움직이는 장애물(보라색 원), 큰 코인(50점), 채팅.
- **틱 시계** : `Task.Delay(33)` 만 쓰니 Windows 에서 실제로 한 번에 약 45ms 가 걸려서 초당 22틱밖에 안 나왔습니다(걸음이 느려지고 입력이 버려짐). 그래서 `Stopwatch` 로 "다음 틱이 와야 할 시각" 까지만 기다리게 바꿨고, 5초에 151틱(초당 약 30)으로 돌아왔습니다.
- **UDP 주소 등록** : 게임 시작 직후 클라가 `HELLO` 를 보내고, TCP 접속과 같은 IP 일 때만 주소로 받아 줍니다.

---

## 7. 확인한 것

| 시험 | 결과 |
|---|---|
| 봇 2개 · 스테이지 1 | 3.3초, 첫 시도에 클리어 (90점) |
| 봇 2개 · 스테이지 2 | 8.0초, 첫 시도에 클리어 (100점) |
| 봇 2개 · 스테이지 3 | 27.0초, 4번째 시도에 클리어 (봇이 움직이는 장애물에 여러 번 닿음) |
| 닉네임 중복 · 1글자 · 공백 | DUPLICATE · INVALID 로 거절 |
| `--speedhack` 봇 | 서버가 입력 193개를 버림. 클리어 시간이 보통 봇과 거의 같음 (8.2초 vs 8.7초) |
| 게임 중 한 명이 나감 | 남은 사람에게 PARTNER_LEFT, 판은 ABANDON |
| MongoDB 꺼짐 | 3초 뒤 "MongoDB 없이 시작" 하고 게임은 정상 |
