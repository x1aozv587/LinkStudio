{
  "schemaVersion": 1,
  "name": "安信可 Rd-01 基本信息",
  "description": "F4 F3 F2 F1 0D 00 02 AA 02 51 00 00 00 00 3B 00 00 55 00 F8 F7 F6 F5，仅正常模式。状态 0 无目标、1 运动、2 静止、3 两者都有",
  "rules": [
    {
      "name": "安信可 Rd-01 基本信息",
      "kind": "BinaryFrame",
      "enabled": true,
      "binaryNodes": [
        {
          "kind": "Const",
          "key": "header",
          "name": "帧头",
          "constHex": "F4 F3 F2 F1 0D 00 02 AA"
        },
        {
          "kind": "Scalar",
          "key": "state",
          "name": "目标状态",
          "scalarType": "UInt8"
        },
        {
          "kind": "Scalar",
          "key": "movingDistance",
          "name": "运动目标距离",
          "scalarType": "UInt16",
          "unit": "cm"
        },
        {
          "kind": "Scalar",
          "key": "movingEnergy",
          "name": "运动能量",
          "scalarType": "UInt8"
        },
        {
          "kind": "Scalar",
          "key": "staticDistance",
          "name": "静止目标距离",
          "scalarType": "UInt16",
          "unit": "cm"
        },
        {
          "kind": "Scalar",
          "key": "staticEnergy",
          "name": "静止能量",
          "scalarType": "UInt8"
        },
        {
          "kind": "Scalar",
          "key": "distance",
          "name": "探测距离",
          "scalarType": "UInt16",
          "unit": "cm"
        },
        {
          "kind": "Const",
          "key": "tail",
          "name": "固定尾部",
          "constHex": "55 00 F8 F7 F6 F5"
        }
      ]
    }
  ]
}
