#version 460 core
#extension GL_GOOGLE_include_directive : require
#include "lighting.glsl"

layout(location = 0) in vec3 surfaceColor;
layout(location = 0) out vec4 outputColor;

void main()
{
    vec3 moonlight = lightSurface(surfaceColor);
    outputColor = vec4(moonlight + vec3(0.01, 0.01, 0.02), 1.0);
}
