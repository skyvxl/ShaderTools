vec3 lightSurface(vec3 albedo)
{
#if NIGHT
    return albedo * vec3(0.12, 0.18, 0.35);
#else
    return albedo * vec3(1.0, 0.95, 0.85);
#endif
}
