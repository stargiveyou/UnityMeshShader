// MeshletExampleSnow.shader 의 표면 계산을 meshlet 셰이더로 옮긴 것 (2026-12-29). "Meshlet 셰이더 만들기" 창이 만든 파일의 함수 자리에 들어간다.
// 원본과 다른 곳: 텍스처 읽기 (Sample_이름), UnpackNormalScale → MeshletUnpackNormalRGorAG (공통 부분에서는 URP 함수를 쓸 수 없다), 키워드 → 값.

#if defined(MESHLET_SHADER_COMMON)

float Snow_Mask(float3 normalWS)
{
    return saturate(pow(saturate(normalize(normalWS).y), _SnowSharpness) * _SnowAmount);
}

float Snow_Alpha(float2 uv)
{
    return Sample_BaseMap(uv * _BaseMap_ST.xy + _BaseMap_ST.zw).a * _BaseColor.a;
}

float3 Snow_NormalTS(MeshletPixel i)
{
    float3 rock = MeshletUnpackNormalRGorAG(Sample_BumpMap(i.uv * _BaseMap_ST.xy + _BaseMap_ST.zw), _BumpScale);
    float3 snow = MeshletUnpackNormalRGorAG(Sample_SnowNormal(i.uv * _SnowMap_ST.xy + _SnowMap_ST.zw), 1.0);
    return normalize(lerp(rock, snow, Snow_Mask(i.normalWS)));
}

#elif defined(MESHLET_SHADER_SURFACE)

float3 Snow_Sparkle(float3 positionWS)
{
    float3 wave = sin(positionWS * float3(23.0, 19.0, 29.0));
    return _SparkleColor.rgb * pow(saturate(wave.x * wave.y * wave.z), 2.0);
}

SurfaceData Snow_Surface(MeshletPixel i)
{
    SurfaceData s = MeshletStandardSurface(i);
    float mask = Snow_Mask(i.normalWS);
    float3 rock = Sample_BaseMap(TRANSFORM_TEX(i.uv, _BaseMap)).rgb * _BaseColor.rgb;
    float3 snow = Sample_SnowMap(TRANSFORM_TEX(i.uv, _SnowMap)).rgb * _SnowColor.rgb;
    s.albedo = half3(lerp(rock, snow, mask));
    s.metallic = 0.0;
    s.smoothness = half(lerp(_Smoothness, _SnowSmoothness, mask));
    s.occlusion = 1.0;
    s.alpha = half(Snow_Alpha(i.uv));
    s.normalTS = half3(Snow_NormalTS(i));
    s.emission = _SnowSparkle > 0.5 ? half3(Snow_Sparkle(i.positionWS) * mask) : half3(0.0, 0.0, 0.0);
    return s;
}

#endif
