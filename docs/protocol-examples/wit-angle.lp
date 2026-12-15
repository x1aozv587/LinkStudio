{
  "schemaVersion": 1,
  "name": "维特智能 WIT 角度帧 0x53",
  "description": "55 53 00 20 00 C0 00 40 01 00 C9，横滚 45°，俯仰 -90°，航向 90°",
  "rules": [
    {
      "name": "维特智能 WIT 角度帧 0x53",
      "kind": "BinaryFrame",
      "enabled": true,
      "binaryNodes": [
        {
          "kind": "Const",
          "key": "header",
          "name": "帧头",
          "constHex": "55 53"
        },
        {
          "kind": "Scalar",
          "key": "roll",
          "name": "横滚角",
          "scalarType": "Int16",
          "unit": "°",
          "scale": 0.0054931640625
        },
        {
          "kind": "Scalar",
          "key": "pitch",
          "name": "俯仰角",
          "scalarType": "Int16",
          "unit": "°",
          "scale": 0.0054931640625
        },
        {
          "kind": "Scalar",
          "key": "yaw",
          "name": "航向角",
          "scalarType": "Int16",
          "unit": "°",
          "scale": 0.0054931640625
        },
        {
          "kind": "Scalar",
          "key": "version",
          "name": "版本号",
          "scalarType": "UInt16"
        },
        {
          "kind": "Checksum",
          "key": "check",
          "name": "校验",
          "checksumKind": "Sum8"
        }
      ]
    }
  ]
}
