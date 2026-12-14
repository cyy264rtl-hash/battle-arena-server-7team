using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using MySqlConnector;
using Newtonsoft.Json;

namespace BattleArenaServer
{
    /// <summary>
    /// stages · item_types — 기획 데이터 읽기
    ///
    /// 서버 시작 때 한 번 읽어서 메모리에 둡니다 (README 5장 "DB(stages) → 메모리").
    /// 판정할 때마다 DB 에 물어보면 틱(33ms) 안에 끝나지 않습니다.
    /// </summary>
    public static class StageRepository
    {
        public static async Task<List<Stage>> LoadAllAsync()
        {
            var list = new List<Stage>();

            await using MySqlConnection conn = await Db.OpenAsync();
            await using var cmd = new MySqlCommand("SELECT id, name, map_data FROM stages ORDER BY id", conn);
            await using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
            {
                int    id   = reader.GetInt32(0);
                string name = reader.GetString(1);
                string json = reader.GetString(2);

                string[]? rows = JsonConvert.DeserializeObject<string[]>(json);
                if (rows == null) throw new FormatException($"stages.id {id} 의 map_data 가 비어 있습니다");

                list.Add(Stage.Parse(id, name, rows));     // 맵이 깨져 있으면 여기서 예외
            }
            return list;
        }

        public static async Task LoadItemTypesAsync()
        {
            await using MySqlConnection conn = await Db.OpenAsync();
            await using var cmd = new MySqlCommand("SELECT id, score FROM item_types", conn);
            await using var reader = await cmd.ExecuteReaderAsync();

            while (await reader.ReadAsync())
                ItemTypes.SetPoints(reader.GetInt32(0), reader.GetInt32(1));
        }
    }
}
