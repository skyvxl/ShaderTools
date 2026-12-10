#version 450

layout(location = 0) out vec4 outputColor;

void main()
{
#if defined(FOG) && QUALITY >= 2
    outputColor = vec4(0.6, 0.7, 0.8, 1.0);
#else
    outputColor = vec4(1.0);
#endif

#ifdef DEBUG_COLOR
    outputColor.rgb = vec3(1.0, 0.0, 0.0);
#endif
}
