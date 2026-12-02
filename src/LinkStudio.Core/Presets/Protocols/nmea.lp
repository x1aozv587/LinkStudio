{
  "schemaVersion": 1,
  "name": "NMEA 0183 卫星定位协议",
  "description": "解析标准 NMEA 0183 语句（GGA / RMC / GSV / GSA），支持通过 nmeaSentenceTypes 过滤语句类型",
  "rules": [
    {
      "id": "preset-nmea",
      "name": "NMEA 0183 定位协议",
      "enabled": true,
      "kind": "Nmea",
      "nmeaSentenceTypes": []
    }
  ]
}
