{
  "schemaVersion": 1,
  "name": "涂鸦 Wi-Fi MCU 基础帧",
  "description": "55 AA 00 00 00 00 FF，数据保留 HEX",
  "rules": [
    {
      "name": "涂鸦 Wi-Fi MCU 基础帧",
      "kind": "BinaryFrame",
      "enabled": true,
      "binaryNodes": [
        {
          "key": "header",
          "name": "帧头",
          "kind": "Const",
          "constHex": "55 AA"
        },
        {
          "key": "version",
          "name": "版本",
          "kind": "Scalar",
          "scalarType": "UInt8",
          "isBigEndian": false
        },
        {
          "key": "cmd",
          "name": "命令",
          "kind": "Scalar",
          "scalarType": "UInt8",
          "isBigEndian": false
        },
        {
          "key": "len",
          "name": "数据长度",
          "kind": "Length",
          "scalarType": "UInt16",
          "isBigEndian": true,
          "targetNodeKey": "payload"
        },
        {
          "key": "payload",
          "name": "数据",
          "kind": "Bytes",
          "lengthRefKey": "len"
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
