{
  "schemaVersion": 1,
  "name": "二进制打包协议",
  "description": "AA 55 + cmd(1) + crc16(2) + len(1) + data[len] 二进制结构体帧示例，含日志(0x01)与IMU遥测(0x03)两条命令",
  "rules": [
    {
      "id": "preset-bin-pack",
      "name": "二进制打包协议",
      "enabled": true,
      "kind": "BinaryFrame",
      "syncHeaderHex": "AA 55",
      "cmdOffset": 2,
      "cmdSize": 1,
      "checksumKind": "Crc16Modbus",
      "checksumAtEnd": false,
      "checksumOffset": 3,
      "checksumIsBigEndian": false,
      "lengthOffset": 5,
      "lengthSize": 1,
      "lengthIsBigEndian": false,
      "payloadOffset": 6,
      "commandRules": [
        {
          "commandId": 1,
          "name": "二进制日志",
          "fields": [
            {
              "key": "log.level",
              "offset": 0,
              "dataType": "UInt8",
              "scale": 1,
              "enumMap": {
                "0": "DEBUG",
                "1": "INFO",
                "2": "WARN",
                "3": "ERROR"
              }
            },
            {
              "key": "log.ts",
              "offset": 1,
              "dataType": "UInt32",
              "isBigEndian": false,
              "scale": 1,
              "unit": "ms"
            },
            {
              "key": "log.tag",
              "offset": 5,
              "length": 8,
              "dataType": "Utf8String",
              "scale": 1
            },
            {
              "key": "log.msg",
              "offset": 13,
              "dataType": "RestUtf8",
              "scale": 1
            }
          ]
        },
        {
          "commandId": 3,
          "name": "二进制 IMU 遥测",
          "fields": [
            {
              "key": "bin.ax",
              "offset": 0,
              "dataType": "Int16",
              "isBigEndian": false,
              "scale": 0.001,
              "unit": "g"
            },
            {
              "key": "bin.ay",
              "offset": 2,
              "dataType": "Int16",
              "isBigEndian": false,
              "scale": 0.001,
              "unit": "g"
            },
            {
              "key": "bin.az",
              "offset": 4,
              "dataType": "Int16",
              "isBigEndian": false,
              "scale": 0.001,
              "unit": "g"
            }
          ]
        }
      ]
    }
  ]
}
