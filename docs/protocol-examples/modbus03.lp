{
  "schemaVersion": 1,
  "name": "Modbus RTU 站1 03正常响应",
  "description": "01 03 04 00 0A 00 14 DA 3E，仅接收正常响应，寄存器数据保留 HEX",
  "rules": [
    {
      "name": "Modbus RTU 站1 03正常响应",
      "kind": "BinaryFrame",
      "enabled": true,
      "binaryNodes": [
        {
          "key": "header",
          "name": "帧头",
          "kind": "Const",
          "constHex": "01 03"
        },
        {
          "key": "len",
          "name": "数据长度",
          "kind": "Length",
          "scalarType": "UInt8",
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
          "checksumKind": "Crc16Modbus"
        }
      ]
    }
  ]
}
