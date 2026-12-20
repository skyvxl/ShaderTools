#version 460 core
#extension GL_GOOGLE_include_directive : require
#include "lighting.glsl"

layout(location = 0) in vec3 surfaceColor;
layout(location = 0) out vec4 outputColor;

void main()
{
    outputColor = vec4(lightSurface(surfaceColor), 1.0);
}
