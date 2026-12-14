using System;
using System.Collections.Generic;

namespace BattleArenaServer
{
    /// <summary>
    /// 스테이지 하나 (DB 의 stages 한 줄)
    ///
    /// 맵은 글자 격자입니다. DB설계/README.md 3장 표 + 움직이는 장애물 두 글자를 더했습니다.
    ///
    ///   #  벽         못 들어감
    ///   .  빈칸
    ///   X  장애물     닿으면 사망
    ///   C  코인       item_types 1번 (COIN)
    ///   B  큰 코인    item_types 2번 (BIG_COIN)
    ///   G  종점       두 명 다 있어야 클리어
    ///   S  출발점 후보 (게임 중에는 빈칸)
    ///   &gt;  움직이는 장애물 (가로로 왕복)
    ///   v  움직이는 장애물 (세로로 왕복)
    ///
    /// 서버가 판정에 쓰는 것은 Walls / Obstacles / Goals 이고,
    /// 코인 · 출발점 · 움직이는 장애물은 따로 목록으로 뽑아 둡니다.
    /// </summary>
    public class Stage
    {
        public int      Id;
        public string   Name = "";
        public int      Width;
        public int      Height;
        public string[] Rows = new string[0];

        public bool[,] Walls     = new bool[0, 0];
        public bool[,] Obstacles = new bool[0, 0];
        public bool[,] Goals     = new bool[0, 0];

        public readonly List<(int X, int Y)>             Spawns = new();
        public readonly List<(int X, int Y, int TypeId)> Coins  = new();
        public readonly List<(int X, int Y, int Dx, int Dy)> Movers = new();

        public bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Width && y < Height;
        public bool IsWall(int x, int y)   => !InBounds(x, y) || Walls[x, y];

        /// <summary>
        /// 클라이언트에 보낼 맵 (코인 · 출발점 · 움직이는 장애물은 빈칸으로)
        ///
        /// 코인은 먹으면 사라지고 사망하면 다시 생겨서 따로 보냅니다.
        /// 맵에 그대로 두면 클라가 "먹은 코인" 을 맵에서 다시 그릴 수 있습니다.
        /// </summary>
        public string[] ClientMap()
        {
            var result = new string[Height];
            for (int y = 0; y < Height; y++)
            {
                char[] row = Rows[y].ToCharArray();
                for (int x = 0; x < row.Length; x++)
                    if ("CBS>v".IndexOf(row[x]) >= 0) row[x] = '.';
                result[y] = new string(row);
            }
            return result;
        }

        /// <summary>
        /// 글자 격자를 읽어서 스테이지를 만듭니다
        ///
        /// 잘못된 맵(줄 길이가 다름, 출발점 2개 미만, 종점 없음)은 예외를 던집니다.
        /// DB 에서 읽은 맵이 깨져 있으면 서버 시작 때 바로 알 수 있게 하려는 것입니다.
        /// </summary>
        public static Stage Parse(int id, string name, string[] rows)
        {
            if (rows.Length == 0) throw new FormatException($"스테이지 {id} : 맵이 비어 있습니다");

            int w = rows[0].Length;
            int h = rows.Length;

            var st = new Stage
            {
                Id        = id,
                Name      = name,
                Width     = w,
                Height    = h,
                Rows      = rows,
                Walls     = new bool[w, h],
                Obstacles = new bool[w, h],
                Goals     = new bool[w, h],
            };

            for (int y = 0; y < h; y++)
            {
                if (rows[y].Length != w)
                    throw new FormatException($"스테이지 {id} : {y}번째 줄 길이가 {rows[y].Length} (다른 줄은 {w})");

                for (int x = 0; x < w; x++)
                {
                    switch (rows[y][x])
                    {
                        case '#': st.Walls[x, y]     = true; break;
                        case 'X': st.Obstacles[x, y] = true; break;
                        case 'G': st.Goals[x, y]     = true; break;
                        case 'S': st.Spawns.Add((x, y)); break;
                        case 'C': st.Coins.Add((x, y, ItemTypes.COIN)); break;
                        case 'B': st.Coins.Add((x, y, ItemTypes.BIG_COIN)); break;
                        case '>': st.Movers.Add((x, y, 1, 0)); break;
                        case 'v': st.Movers.Add((x, y, 0, 1)); break;
                        case '.': break;
                        default:
                            throw new FormatException($"스테이지 {id} : 모르는 글자 '{rows[y][x]}' ({x},{y})");
                    }
                }
            }

            if (st.Spawns.Count < 2) throw new FormatException($"스테이지 {id} : 출발점(S)이 2개 이상 있어야 합니다");

            bool hasGoal = false;
            foreach (bool g in st.Goals) hasGoal |= g;
            if (!hasGoal) throw new FormatException($"스테이지 {id} : 종점(G)이 없습니다");

            return st;
        }
    }

    /// <summary>
    /// 아이템 종류 (DB 의 item_types 와 같은 번호)
    ///
    /// 점수는 서버 시작 때 item_types 에서 읽어 덮어씁니다.
    /// DB 가 없으면 아래 기본값을 씁니다.
    /// </summary>
    public static class ItemTypes
    {
        public const int COIN     = 1;
        public const int BIG_COIN = 2;

        private static readonly Dictionary<int, int> _points = new()
        {
            [COIN]     = 10,
            [BIG_COIN] = 50,
        };

        public static int PointsOf(int typeId) => _points.TryGetValue(typeId, out int p) ? p : 0;

        public static void SetPoints(int typeId, int points) => _points[typeId] = points;
    }

    /// <summary>
    /// 스테이지 목록
    ///
    /// 원본은 MySQL 의 stages 테이블입니다 (sql/schema.sql 에 같은 맵이 들어 있습니다).
    /// DB 가 없을 때도 게임은 돌아가야 해서 같은 맵을 코드에도 한 벌 둡니다.
    /// </summary>
    public static class StageCatalog
    {
        private static readonly SortedDictionary<int, Stage> _stages = new();

        public static IEnumerable<Stage> All => _stages.Values;
        public static int Count => _stages.Count;

        public static Stage? Find(int id) => _stages.TryGetValue(id, out Stage? s) ? s : null;

        public static void Replace(IEnumerable<Stage> stages)
        {
            _stages.Clear();
            foreach (var s in stages) _stages[s.Id] = s;
        }

        /// <summary>"1,첫 걸음|2,움직이는 벽" (NICKNAME_OK 에 실어 보냄)</summary>
        public static string Describe()
        {
            var parts = new List<string>();
            foreach (var s in _stages.Values) parts.Add($"{s.Id},{s.Name}");
            return string.Join("|", parts);
        }

        public static void LoadBuiltIn()
        {
            var list = new List<Stage>();
            foreach (var (id, name, map) in BuiltIn)
                list.Add(Stage.Parse(id, name, map.Trim().Replace("\r", "").Split('\n')));
            Replace(list);
        }

        /// <summary>sql/schema.sql 의 INSERT INTO stages 와 같은 맵입니다</summary>
        public static readonly (int Id, string Name, string Map)[] BuiltIn =
        {
            (1, "첫 걸음", @"
###############
#S....C...X..S#
#.###.###.###.#
#.#C....#...#.#
#...###.#.#.#.#
###.....X.#C..#
#S..#.###.###.#
#.C.#...B....G#
###############"),

            (2, "움직이는 벽", @"
###################
#S.....C.....C...S#
#.#####.#####.###.#
#.>.......C.......#
#.###.#######.###.#
#C..#....B....#..C#
#.#.#.###.###.#.#.#
#.#.....>.......#.#
#.#####.##.##.###.#
#S.....X..G..X...S#
###################"),

            (3, "갈림길", @"
#######################
#S.......#C......#...S#
#.#####.##.#####.#.##.#
#.#C..#....#..v..#..#.#
#.#.#.####.#.....##.#.#
#...#..>.....#.B.#..#.#
###.#######.##.###.##.#
#C.....X....#........C#
#.###.####.##.###.###.#
#.#S..#.....>.....#...#
#.#.###.###.#.###.#.#.#
#S....X...#...#..G#S#.#
#######################"),
        };
    }
}
