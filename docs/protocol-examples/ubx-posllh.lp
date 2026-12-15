{
  "schemaVersion": 1,
  "name": "u-blox UBX-NAV-POSLLH",
  "description": "B5 62 01 02 1C 00 40 E2 01 00 07 F9 31 48 4E 04 9E 12 B8 88 00 00 A8 61 00 00 20 03 00 00 14 05 00 00 42 64，仅定位输出帧，示例为合成坐标，定位有效性需另行确认",
  "rules": [
    {
      "name": "u-blox UBX-NAV-POSLLH",
      "kind": "BinaryFrame",
      "enabled": true,
      "binaryNodes": [
        {
          "kind": "Const",
          "key": "header",
          "name": "帧头",
          "constHex": "B5 62"
        },
        {
          "kind": "Const",
          "key": "message",
          "name": "类别、消息号及载荷长度",
          "constHex": "01 02 1C 00"
        },
        {
          "kind": "Scalar",
          "key": "iTOW",
          "name": "GPS 周内时间",
          "scalarType": "UInt32",
          "unit": "ms"
        },
        {
          "kind": "Scalar",
          "key": "lon",
          "name": "经度",
          "scalarType": "Int32",
          "unit": "°",
          "scale": 1e-7
        },
        {
          "kind": "Scalar",
          "key": "lat",
          "name": "纬度",
          "scalarType": "Int32",
          "unit": "°",
          "scale": 1e-7
        },
        {
          "kind": "Scalar",
          "key": "height",
          "name": "椭球高",
          "scalarType": "Int32",
          "unit": "mm"
        },
        {
          "kind": "Scalar",
          "key": "hMSL",
          "name": "海拔",
          "scalarType": "Int32",
          "unit": "mm"
        },
        {
          "kind": "Scalar",
          "key": "hAcc",
          "name": "水平精度",
          "scalarType": "UInt32",
          "unit": "mm"
        },
        {
          "kind": "Scalar",
          "key": "vAcc",
          "name": "垂直精度",
          "scalarType": "UInt32",
          "unit": "mm"
        },
        {
          "kind": "Checksum",
          "key": "check",
          "name": "校验",
          "checksumKind": "UbxFletcher16",
          "checksumStartNodeKey": "message"
        }
      ]
    }
  ]
}
