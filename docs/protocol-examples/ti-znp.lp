{
  "schemaVersion": 1,
  "name": "TI Z-Stack ZNP UART",
  "description": "FE 00 21 01 20，SYS_PING 请求示例。仅解析传输层，命令数据为 HEX",
  "rules": [
    {
      "name": "TI Z-Stack ZNP UART",
      "kind": "BinaryFrame",
      "enabled": true,
      "binaryNodes": [
        {
          "kind": "Const",
          "key": "header",
          "name": "帧头",
          "constHex": "FE"
        },
        {
          "kind": "Length",
          "key": "len",
          "name": "数据长度",
          "scalarType": "UInt8",
          "targetNodeKey": "payload"
        },
        {
          "kind": "BitGroup",
          "key": "cmd0",
          "name": "命令类型及子系统",
          "byteSize": 1,
          "bits": [
            {
              "key": "subsystem",
              "name": "子系统",
              "bitOffset": 0,
              "bitLength": 5
            },
            {
              "key": "type",
              "name": "消息类型",
              "bitOffset": 5,
              "bitLength": 3
            }
          ]
        },
        {
          "kind": "Scalar",
          "key": "cmd1",
          "name": "命令号",
          "scalarType": "UInt8"
        },
        {
          "kind": "Bytes",
          "key": "payload",
          "name": "命令数据",
          "lengthRefKey": "len"
        },
        {
          "kind": "Checksum",
          "key": "check",
          "name": "校验",
          "checksumKind": "Xor8",
          "checksumStartNodeKey": "len"
        }
      ]
    }
  ]
}
