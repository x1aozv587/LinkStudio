{
  "schemaVersion": 1,
  "name": "TFmini Plus 标准帧",
  "description": "59 59 64 00 C8 00 00 08 E6，温度摄氏度 = tempRaw / 8 - 256",
  "rules": [
    {
      "name": "TFmini Plus 标准帧",
      "kind": "BinaryFrame",
      "enabled": true,
      "binaryNodes": [
        {
          "key": "header",
          "name": "帧头",
          "kind": "Const",
          "constHex": "59 59"
        },
        {
          "key": "distance",
          "name": "距离",
          "kind": "Scalar",
          "scalarType": "UInt16",
          "isBigEndian": false,
          "unit": "cm"
        },
        {
          "key": "strength",
          "name": "信号强度",
          "kind": "Scalar",
          "scalarType": "UInt16",
          "isBigEndian": false
        },
        {
          "key": "tempRaw",
          "name": "原始温度",
          "kind": "Scalar",
          "scalarType": "UInt16",
          "isBigEndian": false
        },
        {
          "key": "check",
          "name": "校验",
          "kind": "Checksum",
          "checksumKind": "Sum8"
        }
      ]
    }
  ]
}
