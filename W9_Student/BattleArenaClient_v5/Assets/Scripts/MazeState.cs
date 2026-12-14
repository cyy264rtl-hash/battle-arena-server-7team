using System;
using UnityEngine;

namespace BattleArena
{
    /// <summary>
    /// 서버가 GAME_START 로 보내준 미로
    ///
    ///   '#' 벽 · '.' 빈칸 · 'X' 장애물 · 'G' 종점
    ///   (코인 · 출발점 · 움직이는 장애물은 서버가 지우고 따로 보내 줍니다)
    ///
    /// ★ 좌표는 서버와 같습니다 : (0,0) 이 왼쪽 위, y 는 아래로 커집니다.
    ///   화면(Unity)은 y 가 위로 커지므로 ToWorld 에서 뒤집습니다.
    /// </summary>
    public class MazeMap
    {
        public int Width  { get; private set; }
        public int Height { get; private set; }

        private char[,] _cells;

        public static MazeMap FromRows(string[] rows, int width, int height)
        {
            var map = new MazeMap { Width = width, Height = height, _cells = new char[width, height] };

            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    string row = rows != null && y < rows.Length ? rows[y] : "";
                    map._cells[x, y] = x < row.Length ? row[x] : '#';
                }

            return map;
        }

        /// <summary>맵 밖은 벽으로 봅니다 (서버 Stage.IsWall 과 같음)</summary>
        public char At(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Width || y >= Height) return '#';
            return _cells[x, y];
        }

        public bool IsWall(int x, int y) => At(x, y) == '#';
        public bool IsGoal(int x, int y) => At(x, y) == 'G';

        /// <summary>격자 좌표 → 월드 좌표 (맵 가운데가 (0,0))</summary>
        public Vector3 ToWorld(int x, int y)
        {
            return new Vector3(x - (Width - 1) * 0.5f, (Height - 1) * 0.5f - y, 0f);
        }
    }

    /// <summary>방 안의 플레이어 한 명 (나 또는 상대)</summary>
    public class MazePlayer
    {
        public int    Id;
        public string Nickname = "";
        public int    X;
        public int    Y;
        public bool   Arrived;
        public bool   IsLocal;

        public GameObject Body;
        public GameObject Label;
        public Vector3    Target;    // 상대 캐릭터 보간 목표
    }

    /// <summary>서버가 보내는 "x,y|x,y" · "id,닉,x,y|..." 같은 문자열 자르기</summary>
    public static class Rows
    {
        public static string[][] Split(string s)
        {
            if (string.IsNullOrEmpty(s)) return new string[0][];

            string[] rows = s.Split('|');
            var result = new string[rows.Length][];
            for (int i = 0; i < rows.Length; i++) result[i] = rows[i].Split(',');
            return result;
        }

        public static int Int(string[] f, int i)
        {
            return i < f.Length && int.TryParse(f[i], out int v) ? v : 0;
        }
    }

    /// <summary>
    /// GAME_START 패킷
    ///
    /// Map 이 문자열 배열이라 간단 파서(JsonUtilityWrapper.GetString)로는 못 읽습니다.
    /// 그래서 이것만 Unity 내장 JsonUtility 로 읽습니다. (칸 이름이 서버 클래스와 같아야 함)
    /// </summary>
    [Serializable]
    public class GameStartData
    {
        public int      Type;
        public string   RoomCode;
        public int      StageId;
        public string   StageName;
        public int      Width;
        public int      Height;
        public string[] Map;
        public string   Players;
        public string   Coins;
        public string   Movers;
        public int      Attempt;
    }
}
