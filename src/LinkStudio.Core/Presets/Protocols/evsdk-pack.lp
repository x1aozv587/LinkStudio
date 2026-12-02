{
  "schemaVersion": 1,
  "name": "EVSDK 双层二进制日志与 Shell 协议",
  "description": "外层 pack_data_format_t（CRC16-XMODEM 仅校验载荷，支持 0x06 日志流转发与 0x03 Shell 文本），内层 dbg_log_format_t（A5 FE 同步 + CRC16-CCITT 帧头校验 + 12-bit 位域长度 + 跨包无缝重组）",
  "rules": [
    {
      "id": "evsdk-pack-outer",
      "name": "EVSDK 传输包 (pack_data_format_t)",
      "enabled": true,
      "kind": "BinaryFrame",
      "syncHeaderHex": "",
      "cmdOffset": 0,
      "cmdSize": 1,
      "lengthOffset": 3,
      "lengthSize": 1,
      "lengthIsBigEndian": false,
      "payloadOffset": 4,
      "checksumKind": "Crc16Xmodem",
      "checksumAtEnd": false,
      "checksumOffset": 1,
      "checksumIsBigEndian": false,
      "checksumStartOffset": 4,
      "isInnerOnly": false,
      "commandRules": [
        {
          "commandId": 6,
          "name": "日志输出",
          "forwardToRuleId": "evsdk-dbg-log",
          "fields": []
        },
        {
          "commandId": 3,
          "name": "Shell 脚本",
          "fields": [
            {
              "key": "shell.text",
              "offset": 0,
              "dataType": "RestUtf8",
              "scale": 1
            }
          ]
        },
        {
          "commandId": 1,
          "name": "私有数据",
          "fields": [
            {
              "key": "priv.data",
              "offset": 0,
              "dataType": "HexBytes",
              "scale": 1
            }
          ]
        },
        {
          "commandId": 5,
          "name": "日志设置",
          "fields": [
            {
              "key": "logcfg.data",
              "offset": 0,
              "dataType": "HexBytes",
              "scale": 1
            }
          ]
        },
        {
          "commandId": 16,
          "name": "GSM TX",
          "fields": [
            {
              "key": "gsm.tx",
              "offset": 0,
              "dataType": "RestUtf8",
              "scale": 1
            }
          ]
        },
        {
          "commandId": 17,
          "name": "GSM RX",
          "fields": [
            {
              "key": "gsm.rx",
              "offset": 0,
              "dataType": "RestUtf8",
              "scale": 1
            }
          ]
        }
      ]
    },
    {
      "id": "evsdk-dbg-log",
      "name": "EVSDK 内层日志 (dbg_log_format_t)",
      "enabled": true,
      "kind": "BinaryFrame",
      "syncHeaderHex": "A5 FE",
      "cmdOffset": 0,
      "cmdSize": 0,
      "lengthOffset": 12,
      "lengthSize": 2,
      "lengthIsBigEndian": false,
      "lengthBitOffset": 4,
      "lengthBitLength": 12,
      "payloadOffset": 16,
      "checksumKind": "Crc16Ccitt",
      "checksumAtEnd": false,
      "checksumOffset": 2,
      "checksumIsBigEndian": false,
      "checksumStartOffset": 4,
      "checksumEndOffset": 16,
      "isInnerOnly": true,
      "headerFields": [
        {
          "key": "log.ts",
          "offset": 4,
          "dataType": "UInt32",
          "isBigEndian": false,
          "scale": 1
        },
        {
          "key": "log.ms",
          "offset": 8,
          "dataType": "UInt16",
          "isBigEndian": false,
          "scale": 1,
          "unit": "ms"
        },
        {
          "key": "log.id",
          "offset": 10,
          "dataType": "UInt16",
          "isBigEndian": false,
          "scale": 1
        },
        {
          "key": "log.lvl",
          "offset": 12,
          "dataType": "BitField",
          "bitOffset": 0,
          "bitLength": 4,
          "scale": 1,
          "enumMap": {
            "9": "DEBUG_EX"
          }
        },
        {
          "key": "log.size",
          "offset": 12,
          "length": 2,
          "dataType": "BitField",
          "bitOffset": 4,
          "bitLength": 12,
          "scale": 1
        },
        {
          "key": "log.tag",
          "offset": 14,
          "dataType": "UInt16",
          "isBigEndian": false,
          "scale": 1
        }
      ],
      "commandRules": [
        {
          "commandId": 0,
          "name": "EVSDK 日志",
          "fields": [
            {
              "key": "log.fmtAddr",
              "offset": 0,
              "length": 4,
              "dataType": "HexBytes",
              "scale": 1
            },
            {
              "key": "log.args",
              "offset": 4,
              "length": 0,
              "dataType": "HexBytes",
              "scale": 1
            },
            {
              "key": "log.text",
              "offset": 0,
              "dataType": "RestUtf8",
              "scale": 1
            }
          ]
        }
      ]
    }
  ]
}
