{
  "schemaVersion": 1,
  "name": "LoRa AT 数据协议",
  "description": "解析 +LORADATA:-83, -6, 62421E066457, AA5F..., 2363 格式报文，并对 HEX 载荷进行二级字节拆包",
  "rules": [
    {
      "id": "preset-lora-at",
      "name": "LoRa AT 数据",
      "enabled": true,
      "kind": "TextDelimited",
      "linePrefix": "+LORADATA:",
      "delimiter": ",",
      "trimWhitespace": true,
      "textColumns": [
        {
          "index": 0,
          "key": "lora.rssi",
          "type": "Number",
          "unit": "dBm",
          "scale": 1
        },
        {
          "index": 1,
          "key": "lora.snr",
          "type": "Number",
          "unit": "dB",
          "scale": 1
        },
        {
          "index": 2,
          "key": "lora.mac",
          "type": "Text",
          "scale": 1
        },
        {
          "index": 3,
          "key": "lora.payload",
          "type": "Hex",
          "scale": 1,
          "subBinaryFields": [
            {
              "key": "lora.head",
              "offset": 0,
              "length": 2,
              "dataType": "HexBytes",
              "isBigEndian": false,
              "scale": 1
            },
            {
              "key": "lora.pktType",
              "offset": 6,
              "length": 0,
              "dataType": "UInt8",
              "isBigEndian": false,
              "scale": 1
            }
          ]
        },
        {
          "index": 4,
          "key": "lora.seq",
          "type": "Number",
          "scale": 1
        }
      ]
    }
  ]
}
