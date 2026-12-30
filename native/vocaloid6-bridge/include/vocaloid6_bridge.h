#pragma once

#include <stddef.h>

#ifdef __cplusplus
extern "C" {
#endif

typedef struct Vocaloid6Engine Vocaloid6Engine;

typedef struct Vocaloid6Render {
    float* samples;
    size_t sample_count;
    float* pitches;
    size_t pitch_count;
    double pitch_frame_ms;
    char* notes_json;
    char* positions_json;
} Vocaloid6Render;

void vocaloid6_free(void* pointer);
char* vocaloid6_scan(const char* root, char** error);
Vocaloid6Engine* vocaloid6_open(const char* directory, int speaker, char** error);
void vocaloid6_close(Vocaloid6Engine* engine);
int vocaloid6_render(Vocaloid6Engine* engine, const char* score_json,
                     Vocaloid6Render* result, char** error);
void vocaloid6_render_free(Vocaloid6Render* result);

#ifdef __cplusplus
}
#endif
