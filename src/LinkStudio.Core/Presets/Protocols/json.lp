{
  "schemaVersion": 1,
  "name": "JSON 通用协议",
  "description": "自动提取单行中的 JSON 对象并展平为点分字段名（如 imu.ax、temp），可直接修改本文件定制前缀或根路径",
  "rules": [
    {
      "id": "preset-json",
      "name": "JSON 通用解析",
      "enabled": true,
      "kind": "JsonObject",
      "jsonRootPath": "",
      "jsonKeyPrefix": "",
      "jsonFlattenNested": true
    }
  ]
}
