{
  "schemaVersion": 1,
  "name": "迪文 DGUS II 单字 VP 返回",
  "description": "5A A5 06 83 54 36 01 00 01，仅无 CRC 的 0x83 单字返回或上报，VP 和数值为大端无符号整数",
  "rules": [
    {
      "name": "迪文 DGUS II 单字 VP 返回",
      "kind": "BinaryFrame",
      "enabled": true,
      "binaryNodes": [
        {
          "kind": "Const",
          "key": "header",
          "name": "帧头",
          "constHex": "5A A5 06 83"
        },
        {
          "kind": "Scalar",
          "key": "vp",
          "name": "VP 地址",
          "scalarType": "UInt16",
          "isBigEndian": true
        },
        {
          "kind": "Const",
          "key": "words",
          "name": "字数",
          "constHex": "01"
        },
        {
          "kind": "Scalar",
          "key": "value",
          "name": "寄存器值",
          "scalarType": "UInt16",
          "isBigEndian": true
        }
      ]
    }
  ]
}
